#if WINDOWS_BLE
using System.Globalization;
using System.Runtime.InteropServices.WindowsRuntime;
using Windows.Devices.Bluetooth;
using Windows.Devices.Bluetooth.Advertisement;
using Windows.Devices.Bluetooth.GenericAttributeProfile;

namespace HuaweiHROverlay.Core.Platforms;

public sealed class WindowsBleBackend : IBlePlatformBackend
{
    private readonly object _watcherLock = new();
    private BluetoothLEAdvertisementWatcher? _watcher;
    private int _disposed;

    public string PlatformName => "Windows WinRT BLE";
    public bool IsScanning { get; private set; }

    public event EventHandler<BleAdvertisementPacket>? AdvertisementReceived;
    public event EventHandler<string>? StatusMessage;
    public event EventHandler? ScanStoppedUnexpectedly;

    public Task StartScanningAsync()
    {
        if (Volatile.Read(ref _disposed) != 0) return Task.CompletedTask;

        lock (_watcherLock)
        {
            if (IsScanning) return Task.CompletedTask;

            BluetoothLEAdvertisementWatcher? watcher = null;
            try
            {
                watcher = new BluetoothLEAdvertisementWatcher
                {
                    ScanningMode = BluetoothLEScanningMode.Active
                };
                watcher.Received += OnReceived;
                watcher.Stopped += OnStopped;
                watcher.Start();
                _watcher = watcher;
                IsScanning = true;
            }
            catch (Exception ex)
            {
                if (watcher != null)
                {
                    watcher.Received -= OnReceived;
                    watcher.Stopped -= OnStopped;
                    try { watcher.Stop(); } catch { }
                }
                _watcher = null;
                IsScanning = false;
                StatusMessage?.Invoke(this, $"Windows BLE scanner could not start: {ex.Message}. Ensure Bluetooth is enabled.");
                ScanStoppedUnexpectedly?.Invoke(this, EventArgs.Empty);
            }
        }

        return Task.CompletedTask;
    }

    public Task StopScanningAsync()
    {
        BluetoothLEAdvertisementWatcher? watcher;
        lock (_watcherLock)
        {
            watcher = _watcher;
            _watcher = null;
            if (!IsScanning && watcher == null) return Task.CompletedTask;
            IsScanning = false;
        }

        if (watcher != null)
        {
            watcher.Received -= OnReceived;
            watcher.Stopped -= OnStopped;
            try { watcher.Stop(); } catch { }
        }

        return Task.CompletedTask;
    }

    public async Task<IBleGattSession?> ConnectAsync(string deviceId, string deviceName, CancellationToken ct = default)
    {
        if (Volatile.Read(ref _disposed) != 0 || ct.IsCancellationRequested)
            return null;

        if (!ulong.TryParse(deviceId, NumberStyles.HexNumber, null, out ulong address))
        {
            StatusMessage?.Invoke(this, "Invalid Bluetooth hex address.");
            return null;
        }

        var session = new WindowsGattSession(deviceId, deviceName);
        bool ok = await session.OpenAsync(address, msg => StatusMessage?.Invoke(this, msg), ct).ConfigureAwait(false);
        if (!ok)
        {
            await session.DisposeAsync().ConfigureAwait(false);
            return null;
        }
        return session;
    }

    private void OnReceived(BluetoothLEAdvertisementWatcher sender, BluetoothLEAdvertisementReceivedEventArgs args)
    {
        if (Volatile.Read(ref _disposed) != 0) return;

        ulong addr = args.BluetoothAddress;
        string id = addr.ToString("X12");
        string? name = args.Advertisement.LocalName?.Trim();
        bool hasHr = args.Advertisement.ServiceUuids.Contains(BleHrPacketParser.HeartRateServiceUuid);
        int rssi = args.RawSignalStrengthInDBm;

        AdvertisementReceived?.Invoke(this, new BleAdvertisementPacket(id, name, rssi, hasHr));
    }

    private void OnStopped(BluetoothLEAdvertisementWatcher sender, BluetoothLEAdvertisementWatcherStoppedEventArgs args)
    {
        lock (_watcherLock)
        {
            if (!IsScanning) return;
            IsScanning = false;
            _watcher = null;
        }

        if (Volatile.Read(ref _disposed) != 0) return;
        StatusMessage?.Invoke(this, $"Windows BLE scanner stopped ({args.Error}).");
        ScanStoppedUnexpectedly?.Invoke(this, EventArgs.Empty);
    }

    public async ValueTask DisposeAsync()
    {
        if (Interlocked.Exchange(ref _disposed, 1) != 0) return;
        await StopScanningAsync().ConfigureAwait(false);
    }

    private sealed class WindowsGattSession : IBleGattSession
    {
        private BluetoothLEDevice? _device;
        private GattDeviceService? _service;
        private GattCharacteristic? _characteristic;
        private int _disposed;

        public string DeviceId { get; }
        public string DeviceName { get; }

        public event EventHandler<int>? BpmReceived;
        public event EventHandler? DisconnectedUnexpectedly;

        public WindowsGattSession(string deviceId, string deviceName)
        {
            DeviceId = deviceId;
            DeviceName = deviceName;
        }

        private bool IsDisposed => Volatile.Read(ref _disposed) != 0;

        public async Task<bool> OpenAsync(ulong address, Action<string> reportStatus, CancellationToken ct)
        {
            try
            {
                ct.ThrowIfCancellationRequested();
                _device = await BluetoothLEDevice.FromBluetoothAddressAsync(address).AsTask(ct).ConfigureAwait(false);
                if (_device == null)
                {
                    reportStatus($"Could not open {DeviceName}. Try pairing in Windows Bluetooth settings.");
                    return false;
                }

                _device.ConnectionStatusChanged += OnConnectionStatusChanged;

                var svcRes = await _device
                    .GetGattServicesForUuidAsync(BleHrPacketParser.HeartRateServiceUuid, BluetoothCacheMode.Uncached)
                    .AsTask(ct)
                    .ConfigureAwait(false);

                if (svcRes.Status != GattCommunicationStatus.Success || svcRes.Services.Count == 0)
                {
                    DisposeServices(svcRes.Services, keepIndex: -1);
                    reportStatus($"Heart Rate Service (0x180D) not found on {DeviceName}. Enable HR Data Broadcast on watch.");
                    return false;
                }

                _service = svcRes.Services[0];
                DisposeServices(svcRes.Services, keepIndex: 0);

                var chRes = await _service
                    .GetCharacteristicsForUuidAsync(BleHrPacketParser.HeartRateMeasurementUuid, BluetoothCacheMode.Uncached)
                    .AsTask(ct)
                    .ConfigureAwait(false);

                if (chRes.Status != GattCommunicationStatus.Success || chRes.Characteristics.Count == 0)
                {
                    reportStatus($"Heart Rate Measurement (0x2A37) not found on {DeviceName}.");
                    return false;
                }
                _characteristic = chRes.Characteristics[0];

                var cccd = await _characteristic
                    .WriteClientCharacteristicConfigurationDescriptorAsync(GattClientCharacteristicConfigurationDescriptorValue.Notify)
                    .AsTask(ct)
                    .ConfigureAwait(false);

                if (cccd != GattCommunicationStatus.Success)
                {
                    reportStatus($"Failed to enable GATT notifications on {DeviceName}. Re-enable HR Data Broadcast.");
                    return false;
                }

                if (IsDisposed || ct.IsCancellationRequested)
                    return false;

                _characteristic.ValueChanged += OnValueChanged;
                return true;
            }
            catch (OperationCanceledException)
            {
                return false;
            }
            catch (Exception ex)
            {
                reportStatus($"Windows BLE error ({DeviceName}): {ex.Message}");
                return false;
            }
        }

        private static void DisposeServices(IReadOnlyList<GattDeviceService>? services, int keepIndex)
        {
            if (services == null) return;
            for (int i = 0; i < services.Count; i++)
            {
                if (i == keepIndex) continue;
                try { services[i].Dispose(); } catch { }
            }
        }

        private void OnConnectionStatusChanged(BluetoothLEDevice sender, object args)
        {
            if (IsDisposed || sender.ConnectionStatus != BluetoothConnectionStatus.Disconnected) return;
            DisconnectedUnexpectedly?.Invoke(this, EventArgs.Empty);
        }

        private void OnValueChanged(GattCharacteristic sender, GattValueChangedEventArgs args)
        {
            if (IsDisposed) return;
            byte[] data = args.CharacteristicValue.ToArray();
            if (BleHrPacketParser.TryParseBpm(data, out int bpm))
                BpmReceived?.Invoke(this, bpm);
        }

        public async ValueTask DisposeAsync()
        {
            if (Interlocked.Exchange(ref _disposed, 1) != 0)
                return;

            var ch = Interlocked.Exchange(ref _characteristic, null);
            if (ch != null)
            {
                try
                {
                    ch.ValueChanged -= OnValueChanged;
                    using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(2));
                    await ch.WriteClientCharacteristicConfigurationDescriptorAsync(
                        GattClientCharacteristicConfigurationDescriptorValue.None).AsTask(cts.Token).ConfigureAwait(false);
                }
                catch { }
            }

            var svc = Interlocked.Exchange(ref _service, null);
            try { svc?.Dispose(); } catch { }

            var dev = Interlocked.Exchange(ref _device, null);
            if (dev != null)
            {
                try
                {
                    dev.ConnectionStatusChanged -= OnConnectionStatusChanged;
                    dev.Dispose();
                }
                catch { }
            }
        }
    }
}
#endif
