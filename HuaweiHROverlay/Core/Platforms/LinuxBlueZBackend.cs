using System.Collections.Concurrent;
using Tmds.DBus;

namespace HuaweiHROverlay.Core.Platforms;

[DBusInterface("org.freedesktop.DBus.ObjectManager")]
public interface IBlueZObjectManager : IDBusObject
{
    Task<IDictionary<ObjectPath, IDictionary<string, IDictionary<string, object>>>> GetManagedObjectsAsync();
    Task<IDisposable> WatchInterfacesAddedAsync(
        Action<(ObjectPath path, IDictionary<string, IDictionary<string, object>> interfaces)> handler,
        Action<Exception>? onError = null);
    Task<IDisposable> WatchInterfacesRemovedAsync(
        Action<(ObjectPath path, string[] interfaces)> handler,
        Action<Exception>? onError = null);
}

[DBusInterface("org.bluez.Adapter1")]
public interface IBlueZAdapter1 : IDBusObject
{
    Task SetDiscoveryFilterAsync(IDictionary<string, object> properties);
    Task StartDiscoveryAsync();
    Task StopDiscoveryAsync();
    Task<T> GetAsync<T>(string prop);
}

[DBusInterface("org.bluez.Device1")]
public interface IBlueZDevice1 : IDBusObject
{
    Task ConnectAsync();
    Task DisconnectAsync();
    Task<T> GetAsync<T>(string prop);
    Task<IDictionary<string, object>> GetAllAsync();
    Task<IDisposable> WatchPropertiesAsync(Action<PropertyChanges> handler);
}

[DBusInterface("org.bluez.GattCharacteristic1")]
public interface IBlueZGattCharacteristic1 : IDBusObject
{
    Task StartNotifyAsync();
    Task StopNotifyAsync();
    Task<byte[]> ReadValueAsync(IDictionary<string, object> options);
    Task<IDisposable> WatchPropertiesAsync(Action<PropertyChanges> handler);
}

/// <summary>
/// Native Linux Bluetooth LE backend powered by BlueZ over System D-Bus (org.bluez).
/// Works across Debian/Ubuntu, Arch Linux, Fedora, openSUSE, and derivatives without root privileges.
/// </summary>
public sealed class LinuxBlueZBackend : IBlePlatformBackend
{
    private const string BlueZService = "org.bluez";
    private const string HrServiceUuidStr = "0000180d-0000-1000-8000-00805f9b34fb";
    private const string HrCharUuidStr = "00002a37-0000-1000-8000-00805f9b34fb";

    private readonly SemaphoreSlim _dbusInitGate = new(1, 1);
    private Connection? _dbus;
    private IBlueZObjectManager? _objectManager;
    private IBlueZAdapter1? _adapter;
    private ObjectPath _adapterPath;
    private IDisposable? _interfacesAddedWatcher;
    private IDisposable? _interfacesRemovedWatcher;
    private readonly ConcurrentDictionary<string, IDisposable> _deviceWatchers = new();
    private readonly ConcurrentDictionary<string, ObjectPath> _devicePathsById = new(StringComparer.OrdinalIgnoreCase);
    private int _disposed;

    public string PlatformName => "Linux BlueZ (D-Bus)";
    public bool IsScanning { get; private set; }

    public event EventHandler<BleAdvertisementPacket>? AdvertisementReceived;
    public event EventHandler<string>? StatusMessage;
    public event EventHandler? ScanStoppedUnexpectedly;

    private bool IsDisposed => Volatile.Read(ref _disposed) != 0;

    private async Task<bool> EnsureConnectedToBlueZAsync(CancellationToken ct = default)
    {
        if (IsDisposed) return false;

        await _dbusInitGate.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            if (IsDisposed) return false;

            if (_dbus != null && _objectManager != null && _adapter != null)
            {
                // Verify the cached adapter proxy is still alive and powered.
                try
                {
                    bool stillPowered = await _adapter.GetAsync<bool>("Powered").WaitAsync(ct).ConfigureAwait(false);
                    if (stillPowered) return true;
                    StatusMessage?.Invoke(this, "Bluetooth adapter is powered OFF. Turn Bluetooth on in desktop settings or run 'bluetoothctl power on'.");
                    return false;
                }
                catch (OperationCanceledException)
                {
                    return false;
                }
                catch
                {
                    ResetBlueZConnectionUnlocked();
                }
            }

            try
            {
                _dbus = new Connection(Address.System);
                await _dbus.ConnectAsync().WaitAsync(ct).ConfigureAwait(false);
                _objectManager = _dbus.CreateProxy<IBlueZObjectManager>(BlueZService, new ObjectPath("/"));

                var objects = await _objectManager.GetManagedObjectsAsync().WaitAsync(ct).ConfigureAwait(false);
                var adapterEntry = objects.FirstOrDefault(kv => kv.Value.ContainsKey("org.bluez.Adapter1"));
                if (adapterEntry.Value == null)
                {
                    StatusMessage?.Invoke(this, "No Bluetooth adapter found in BlueZ. Plug in a BT 5.0+ adapter and ensure 'bluetooth' service is running.");
                    ResetBlueZConnectionUnlocked();
                    return false;
                }

                _adapterPath = adapterEntry.Key;
                _adapter = _dbus.CreateProxy<IBlueZAdapter1>(BlueZService, _adapterPath);
                bool powered = false;
                try { powered = await _adapter.GetAsync<bool>("Powered").WaitAsync(ct).ConfigureAwait(false); } catch { }
                if (!powered)
                {
                    StatusMessage?.Invoke(this, "Bluetooth adapter is powered OFF. Turn Bluetooth on in desktop settings or run 'bluetoothctl power on'.");
                    return false;
                }

                return true;
            }
            catch (OperationCanceledException)
            {
                return false;
            }
            catch (Exception ex)
            {
                ResetBlueZConnectionUnlocked();
                StatusMessage?.Invoke(this, $"Could not connect to Linux BlueZ D-Bus: {ex.Message}. Ensure 'sudo systemctl start bluetooth' is active.");
                return false;
            }
        }
        finally
        {
            _dbusInitGate.Release();
        }
    }

    private void ResetBlueZConnectionUnlocked()
    {
        _interfacesAddedWatcher?.Dispose();
        _interfacesAddedWatcher = null;
        _interfacesRemovedWatcher?.Dispose();
        _interfacesRemovedWatcher = null;

        foreach (var d in _deviceWatchers.Values)
            d.Dispose();
        _deviceWatchers.Clear();

        _adapter = null;
        _adapterPath = default;
        _objectManager = null;

        try { _dbus?.Dispose(); } catch { }
        _dbus = null;
    }

    public async Task StartScanningAsync()
    {
        if (IsScanning || IsDisposed) return;
        if (!await EnsureConnectedToBlueZAsync().ConfigureAwait(false) || _objectManager == null || _adapter == null || _dbus == null)
        {
            ScanStoppedUnexpectedly?.Invoke(this, EventArgs.Empty);
            return;
        }

        try
        {
            var objects = await _objectManager.GetManagedObjectsAsync().ConfigureAwait(false);
            foreach (var (path, ifaces) in objects)
            {
                if (ifaces.TryGetValue("org.bluez.Device1", out var props))
                    await TrackAndPublishDeviceAsync(path, props).ConfigureAwait(false);
            }

            _interfacesAddedWatcher = await _objectManager.WatchInterfacesAddedAsync(
                async tuple =>
                {
                    if (IsDisposed) return;
                    if (tuple.interfaces.TryGetValue("org.bluez.Device1", out var props))
                        await TrackAndPublishDeviceAsync(tuple.path, props).ConfigureAwait(false);
                },
                ex =>
                {
                    if (!IsScanning || IsDisposed) return;
                    IsScanning = false;
                    StatusMessage?.Invoke(this, $"BlueZ discovery stream interrupted: {ex.Message}");
                    ScanStoppedUnexpectedly?.Invoke(this, EventArgs.Empty);
                }).ConfigureAwait(false);

            _interfacesRemovedWatcher = await _objectManager.WatchInterfacesRemovedAsync(
                tuple =>
                {
                    if (IsDisposed) return;
                    string removedPath = tuple.path.ToString();

                    if (tuple.interfaces.Contains("org.bluez.Device1"))
                    {
                        if (_deviceWatchers.TryRemove(removedPath, out var w))
                            w.Dispose();
                    }

                    if (tuple.interfaces.Contains("org.bluez.Adapter1")
                        && string.Equals(removedPath, _adapterPath.ToString(), StringComparison.Ordinal))
                    {
                        _adapter = null;
                        if (IsScanning)
                        {
                            IsScanning = false;
                            StatusMessage?.Invoke(this, "Bluetooth adapter was removed or disconnected.");
                            ScanStoppedUnexpectedly?.Invoke(this, EventArgs.Empty);
                        }
                    }
                },
                ex =>
                {
                    if (!IsScanning || IsDisposed) return;
                    IsScanning = false;
                    StatusMessage?.Invoke(this, $"BlueZ object watch interrupted: {ex.Message}");
                    ScanStoppedUnexpectedly?.Invoke(this, EventArgs.Empty);
                }).ConfigureAwait(false);

            try
            {
                await _adapter.SetDiscoveryFilterAsync(new Dictionary<string, object>
                {
                    ["Transport"] = "le",
                    ["DuplicateData"] = true
                }).ConfigureAwait(false);
            }
            catch { /* Some older kernels/controllers reject DuplicateData; standard LE scan still works */ }

            await _adapter.StartDiscoveryAsync().ConfigureAwait(false);
            IsScanning = true;
        }
        catch (Exception ex)
        {
            await CleanupDiscoveryWatchersAsync().ConfigureAwait(false);
            StatusMessage?.Invoke(this, $"BlueZ scan failed: {ex.Message}");
            ScanStoppedUnexpectedly?.Invoke(this, EventArgs.Empty);
        }
    }

    public async Task StopScanningAsync()
    {
        if (!IsScanning) return;
        IsScanning = false;

        await CleanupDiscoveryWatchersAsync().ConfigureAwait(false);

        if (_adapter != null)
        {
            try { await _adapter.StopDiscoveryAsync().ConfigureAwait(false); } catch { }
        }
    }

    private Task CleanupDiscoveryWatchersAsync()
    {
        _interfacesAddedWatcher?.Dispose();
        _interfacesAddedWatcher = null;
        _interfacesRemovedWatcher?.Dispose();
        _interfacesRemovedWatcher = null;

        foreach (var d in _deviceWatchers.Values)
            d.Dispose();
        _deviceWatchers.Clear();
        return Task.CompletedTask;
    }

    private async Task TrackAndPublishDeviceAsync(ObjectPath path, IDictionary<string, object> initialProps)
    {
        if (IsDisposed) return;
        PublishFromProperties(path, initialProps);

        string pathKey = path.ToString();
        if (_dbus == null || _deviceWatchers.ContainsKey(pathKey)) return;

        try
        {
            var devProxy = _dbus.CreateProxy<IBlueZDevice1>(BlueZService, path);
            var watcher = await devProxy.WatchPropertiesAsync(async _ =>
            {
                if (IsDisposed) return;
                try
                {
                    var all = await devProxy.GetAllAsync().ConfigureAwait(false);
                    PublishFromProperties(path, all);
                }
                catch { }
            }).ConfigureAwait(false);

            if (IsDisposed || !_deviceWatchers.TryAdd(pathKey, watcher))
                watcher.Dispose();
        }
        catch { }
    }

    private void PublishFromProperties(ObjectPath path, IDictionary<string, object> props)
    {
        if (IsDisposed) return;
        if (!props.TryGetValue("Address", out var addrObj) || addrObj is not string rawAddr || string.IsNullOrWhiteSpace(rawAddr))
            return;

        string id = rawAddr.Replace(":", "", StringComparison.Ordinal).Trim().ToUpperInvariant();
        _devicePathsById[id] = path;

        string? name = null;
        if (props.TryGetValue("Name", out var nObj) && nObj is string nStr && !string.IsNullOrWhiteSpace(nStr))
            name = nStr.Trim();
        else if (props.TryGetValue("Alias", out var aObj) && aObj is string aStr && !string.IsNullOrWhiteSpace(aStr)
                 && !string.Equals(aStr.Replace("-", ":"), rawAddr, StringComparison.OrdinalIgnoreCase))
            name = aStr.Trim();

        int rssi = 0;
        if (props.TryGetValue("RSSI", out var rObj))
        {
            rssi = rObj switch
            {
                short s => s,
                int i => i,
                long l => (int)l,
                _ => 0
            };
        }

        bool hasHr = false;
        if (props.TryGetValue("UUIDs", out var uuidsObj) && uuidsObj is IEnumerable<string> uuids)
        {
            hasHr = uuids.Any(u => u.Equals(HrServiceUuidStr, StringComparison.OrdinalIgnoreCase)
                                || u.StartsWith("0000180d", StringComparison.OrdinalIgnoreCase));
        }

        AdvertisementReceived?.Invoke(this, new BleAdvertisementPacket(id, name, rssi, hasHr, rawAddr.ToUpperInvariant()));
    }

    public async Task<IBleGattSession?> ConnectAsync(string deviceId, string deviceName, CancellationToken ct = default)
    {
        if (IsDisposed || ct.IsCancellationRequested)
            return null;

        if (!await EnsureConnectedToBlueZAsync(ct).ConfigureAwait(false) || _dbus == null || _objectManager == null)
            return null;

        string normId = deviceId.Replace(":", "", StringComparison.Ordinal).Trim().ToUpperInvariant();
        if (!_devicePathsById.TryGetValue(normId, out ObjectPath devPath))
        {
            try
            {
                var objects = await _objectManager.GetManagedObjectsAsync().WaitAsync(ct).ConfigureAwait(false);
                foreach (var (p, ifaces) in objects)
                {
                    if (ifaces.TryGetValue("org.bluez.Device1", out var props)
                        && props.TryGetValue("Address", out var a) && a is string addr
                        && addr.Replace(":", "", StringComparison.Ordinal).Equals(normId, StringComparison.OrdinalIgnoreCase))
                    {
                        devPath = p;
                        _devicePathsById[normId] = p;
                        break;
                    }
                }
            }
            catch (OperationCanceledException)
            {
                return null;
            }
            catch (Exception ex)
            {
                StatusMessage?.Invoke(this, $"BlueZ lookup error ({deviceName}): {ex.Message}");
                return null;
            }
        }

        if (string.IsNullOrEmpty(devPath.ToString()))
        {
            StatusMessage?.Invoke(this, $"Device {deviceName} not found in BlueZ — run Scan first.");
            return null;
        }

        var session = new BlueZGattSession(_dbus, _objectManager, devPath, normId, deviceName);
        bool ok = await session.OpenAsync(msg => StatusMessage?.Invoke(this, msg), ct).ConfigureAwait(false);
        if (!ok)
        {
            await session.DisposeAsync().ConfigureAwait(false);
            return null;
        }
        return session;
    }

    public async ValueTask DisposeAsync()
    {
        if (Interlocked.Exchange(ref _disposed, 1) != 0)
            return;

        await StopScanningAsync().ConfigureAwait(false);

        await _dbusInitGate.WaitAsync().ConfigureAwait(false);
        try
        {
            ResetBlueZConnectionUnlocked();
        }
        finally
        {
            _dbusInitGate.Release();
            _dbusInitGate.Dispose();
        }
    }

    private sealed class BlueZGattSession(
        Connection dbus,
        IBlueZObjectManager objectManager,
        ObjectPath devicePath,
        string deviceId,
        string deviceName) : IBleGattSession
    {
        private IBlueZDevice1? _device;
        private IBlueZGattCharacteristic1? _char;
        private IDisposable? _charPropWatch;
        private IDisposable? _devPropWatch;
        private int _disposed;

        public string DeviceId { get; } = deviceId;
        public string DeviceName { get; } = deviceName;

        public event EventHandler<int>? BpmReceived;
        public event EventHandler? DisconnectedUnexpectedly;

        private bool IsDisposed => Volatile.Read(ref _disposed) != 0;

        public async Task<bool> OpenAsync(Action<string> reportStatus, CancellationToken ct)
        {
            try
            {
                ct.ThrowIfCancellationRequested();
                _device = dbus.CreateProxy<IBlueZDevice1>(BlueZService, devicePath);

                bool alreadyConnected = false;
                try { alreadyConnected = await _device.GetAsync<bool>("Connected").WaitAsync(ct).ConfigureAwait(false); }
                catch (OperationCanceledException) { throw; }
                catch { }

                if (!alreadyConnected)
                {
                    await _device.ConnectAsync().WaitAsync(ct).ConfigureAwait(false);
                }

                // Wait for GATT ServicesResolved == true (typically 0.5s - 4s on Linux BlueZ)
                for (int i = 0; i < 48; i++)
                {
                    ct.ThrowIfCancellationRequested();
                    bool resolved = false;
                    try { resolved = await _device.GetAsync<bool>("ServicesResolved").WaitAsync(ct).ConfigureAwait(false); }
                    catch (OperationCanceledException) { throw; }
                    catch { }

                    if (resolved) break;
                    await Task.Delay(250, ct).ConfigureAwait(false);
                }

                string prefix = devicePath.ToString() + "/";
                var objects = await objectManager.GetManagedObjectsAsync().WaitAsync(ct).ConfigureAwait(false);
                ObjectPath? hrCharPath = null;

                foreach (var (p, ifaces) in objects)
                {
                    if (!p.ToString().StartsWith(prefix, StringComparison.Ordinal)) continue;
                    if (ifaces.TryGetValue("org.bluez.GattCharacteristic1", out var cProps)
                        && cProps.TryGetValue("UUID", out var uObj) && uObj is string uStr
                        && (uStr.Equals(HrCharUuidStr, StringComparison.OrdinalIgnoreCase)
                            || uStr.StartsWith("00002a37", StringComparison.OrdinalIgnoreCase)))
                    {
                        hrCharPath = p;
                        break;
                    }
                }

                if (hrCharPath == null)
                {
                    reportStatus($"Heart Rate Service (0x180D / 0x2A37) not found on {DeviceName}. Enable HR Data Broadcast on watch.");
                    return false;
                }

                _char = dbus.CreateProxy<IBlueZGattCharacteristic1>(BlueZService, hrCharPath.Value);
                _charPropWatch = await _char.WatchPropertiesAsync(changes =>
                {
                    if (IsDisposed) return;
                    foreach (var kv in changes.Changed)
                    {
                        if (kv.Key == "Value" && kv.Value is byte[] bytes && BleHrPacketParser.TryParseBpm(bytes, out int bpm))
                        {
                            BpmReceived?.Invoke(this, bpm);
                        }
                    }
                }).WaitAsync(ct).ConfigureAwait(false);

                await _char.StartNotifyAsync().WaitAsync(ct).ConfigureAwait(false);

                _devPropWatch = await _device.WatchPropertiesAsync(changes =>
                {
                    if (IsDisposed) return;
                    foreach (var kv in changes.Changed)
                    {
                        if (kv.Key == "Connected" && kv.Value is bool isConn && !isConn)
                        {
                            DisconnectedUnexpectedly?.Invoke(this, EventArgs.Empty);
                        }
                    }
                }).WaitAsync(ct).ConfigureAwait(false);

                return !IsDisposed && !ct.IsCancellationRequested;
            }
            catch (OperationCanceledException)
            {
                return false;
            }
            catch (Exception ex)
            {
                reportStatus($"BlueZ GATT connection error ({DeviceName}): {ex.Message}");
                return false;
            }
        }

        public async ValueTask DisposeAsync()
        {
            if (Interlocked.Exchange(ref _disposed, 1) != 0)
                return;

            Interlocked.Exchange(ref _charPropWatch, null)?.Dispose();
            Interlocked.Exchange(ref _devPropWatch, null)?.Dispose();

            var ch = Interlocked.Exchange(ref _char, null);
            if (ch != null)
            {
                try { await ch.StopNotifyAsync().WaitAsync(TimeSpan.FromSeconds(2)).ConfigureAwait(false); } catch { }
            }

            var dev = Interlocked.Exchange(ref _device, null);
            if (dev != null)
            {
                try { await dev.DisconnectAsync().WaitAsync(TimeSpan.FromSeconds(2)).ConfigureAwait(false); } catch { }
            }
        }
    }
}
