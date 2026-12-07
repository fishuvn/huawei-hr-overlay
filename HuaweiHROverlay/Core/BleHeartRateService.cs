using System.Collections.Concurrent;
using HuaweiHROverlay.Core.Platforms;

namespace HuaweiHROverlay.Core;

public sealed record BleDeviceSessionInfo(string DeviceId, string DeviceName);
public sealed record SessionReconnectStateEventArgs(
    string DeviceId,
    string DeviceName,
    bool IsReconnecting,
    int Attempt = 0,
    TimeSpan? NextRetryDelay = null);

/// <summary>
/// Cross-platform Bluetooth LE Heart Rate coordinator.
/// Automatically selects Windows WinRT, Linux BlueZ (D-Bus), or macOS CoreBluetooth at runtime,
/// manages multiple concurrent watch sessions with per-device synchronization, and handles
/// automatic signal-drop reconnection using exponential backoff with jitter.
/// </summary>
public sealed class BleHeartRateService : IAsyncDisposable
{
    private sealed class DeviceSlot
    {
        public readonly object Sync = new();
        public long Generation;
        public long Sequence;
        public string DeviceName = string.Empty;
        public IBleGattSession? Session;
        public Task<bool>? InFlightConnect;
        public CancellationTokenSource? ConnectCts;
        public CancellationTokenSource? ReconnectCts;
        public Task? ReconnectWorker;
        public bool ManuallyDisconnected;

        public bool IsActiveUnsafe => Session != null || ReconnectCts != null || ReconnectWorker != null;
    }

    private readonly IBlePlatformBackend _backend;
    private readonly ReconnectBackoffPolicy _backoffPolicy;
    private readonly Func<TimeSpan, CancellationToken, Task> _delayAsync;
    private readonly ConcurrentDictionary<string, DeviceSlot> _slots = new(StringComparer.OrdinalIgnoreCase);
    private readonly Dictionary<string, (string Name, bool HasHr, string? DisplayAddr)> _adCache = new(StringComparer.OrdinalIgnoreCase);
    private readonly object _adLock = new();
    private readonly SemaphoreSlim _scanGate = new(1, 1);
    private readonly CancellationTokenSource _serviceCts = new();
    private readonly ConcurrentDictionary<int, Task> _backgroundTasks = new();
    private int _nextBgTaskId;
    private int _disposed;

    public event EventHandler<HeartRateReading>? HeartRateChanged;
    public event EventHandler<BleDeviceInfo>? DeviceDiscovered;
    public event EventHandler<string>? StatusChanged;
    public event EventHandler<BleDeviceSessionInfo>? SessionAdded;
    public event EventHandler<BleDeviceSessionInfo>? SessionRemoved;
    public event EventHandler<SessionReconnectStateEventArgs>? SessionReconnectStateChanged;
    public event EventHandler? ScanningStoppedUnexpectedly;

    public string PlatformBackendName => _backend.PlatformName;
    public bool IsScanning => _backend.IsScanning;
    public bool AutoReconnect { get; set; } = true;

    public int SessionCount
    {
        get
        {
            int count = 0;
            foreach (var slot in _slots.Values)
            {
                lock (slot.Sync)
                {
                    if (slot.IsActiveUnsafe) count++;
                }
            }
            return count;
        }
    }

    public bool IsConnectedOrReconnecting(string deviceId)
    {
        string key = NormalizeKey(deviceId);
        if (string.IsNullOrEmpty(key) || !_slots.TryGetValue(key, out var slot))
            return false;

        lock (slot.Sync)
        {
            return slot.IsActiveUnsafe;
        }
    }

    public BleHeartRateService(
        IBlePlatformBackend? customBackend = null,
        ReconnectBackoffPolicy? backoffPolicy = null,
        Func<TimeSpan, CancellationToken, Task>? delayAsync = null)
    {
        _backend = customBackend ?? CreateDefaultBackend();
        _backoffPolicy = backoffPolicy ?? ReconnectBackoffPolicy.Default;
        _delayAsync = delayAsync ?? ((delay, ct) => Task.Delay(delay, ct));

        _backend.AdvertisementReceived += OnBackendAdvertisement;
        _backend.StatusMessage += OnBackendStatusMessage;
        _backend.ScanStoppedUnexpectedly += OnBackendScanStoppedUnexpectedly;
    }

    private static IBlePlatformBackend CreateDefaultBackend()
    {
#if WINDOWS_BLE
        return new WindowsBleBackend();
#else
        if (OperatingSystem.IsLinux())
            return new LinuxBlueZBackend();
        if (OperatingSystem.IsMacOS())
            return new MacCoreBluetoothBackend();
        return new UnsupportedBleBackend();
#endif
    }

    private bool IsDisposed => Volatile.Read(ref _disposed) != 0;

    private static string NormalizeKey(string deviceId) =>
        string.IsNullOrWhiteSpace(deviceId) ? string.Empty : deviceId.Trim().ToUpperInvariant();

    public async Task StartScanningAsync()
    {
        if (IsDisposed) return;

        await _scanGate.WaitAsync().ConfigureAwait(false);
        try
        {
            if (IsDisposed || _backend.IsScanning) return;
            lock (_adLock) _adCache.Clear();
            RaiseStatus($"Scanning via {_backend.PlatformName}… (ensure HR Data Broadcast is ON)");
            await _backend.StartScanningAsync().ConfigureAwait(false);
        }
        finally
        {
            _scanGate.Release();
        }
    }

    public async Task StopScanningAsync()
    {
        await _scanGate.WaitAsync().ConfigureAwait(false);
        try
        {
            if (!_backend.IsScanning) return;
            await _backend.StopScanningAsync().ConfigureAwait(false);
            if (!IsDisposed)
                RaiseStatus("Scan stopped.");
        }
        finally
        {
            _scanGate.Release();
        }
    }

    public async Task<bool> ConnectAsync(string deviceId, string deviceName, CancellationToken ct = default)
    {
        if (IsDisposed) return false;

        string key = NormalizeKey(deviceId);
        if (string.IsNullOrEmpty(key)) return false;

        string displayName = string.IsNullOrWhiteSpace(deviceName) ? key : deviceName.Trim();
        var slot = _slots.GetOrAdd(key, _ => new DeviceSlot());

        Task<bool>? existingConnect = null;
        CancellationTokenSource? priorReconnectCts = null;
        Task? priorReconnectWorker = null;
        CancellationTokenSource? connectCts = null;
        TaskCompletionSource<bool>? connectTcs = null;
        long myGen = 0;

        bool alreadyConnected = false;

        lock (slot.Sync)
        {
            if (IsDisposed) return false;

            if (slot.Session != null)
            {
                alreadyConnected = true;
            }
            else if (slot.InFlightConnect != null)
            {
                existingConnect = slot.InFlightConnect;
            }
            else
            {
                priorReconnectCts = slot.ReconnectCts;
                priorReconnectWorker = slot.ReconnectWorker;
                slot.ReconnectCts = null;
                slot.ReconnectWorker = null;

                slot.ManuallyDisconnected = false;
                slot.DeviceName = displayName;
                myGen = ++slot.Generation;

                connectCts = CancellationTokenSource.CreateLinkedTokenSource(_serviceCts.Token, ct);
                connectTcs = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
                slot.ConnectCts = connectCts;
                slot.InFlightConnect = connectTcs.Task;
            }
        }

        if (alreadyConnected)
        {
            RaiseStatus($"Already connected to {displayName}.");
            return true;
        }

        if (existingConnect != null)
        {
            return ct.CanBeCanceled
                ? await existingConnect.WaitAsync(ct).ConfigureAwait(false)
                : await existingConnect.ConfigureAwait(false);
        }

        try
        {
            // Cancel and wait for any superseded reconnect worker outside the lock.
            if (priorReconnectCts != null)
            {
                try { priorReconnectCts.Cancel(); } catch (ObjectDisposedException) { }
            }
            if (priorReconnectWorker != null)
            {
                try { await priorReconnectWorker.ConfigureAwait(false); } catch { }
            }

            RaiseStatus($"Connecting to {displayName}…");

            IBleGattSession? candidate = null;
            try
            {
                candidate = await _backend.ConnectAsync(key, displayName, connectCts!.Token).ConfigureAwait(false);
            }
            catch (OperationCanceledException)
            {
                candidate = null;
            }
            catch (Exception ex)
            {
                RaiseStatus($"BLE connection error ({displayName}): {ex.Message}");
                candidate = null;
            }

            if (candidate == null)
            {
                ClearInFlightConnect(slot, connectTcs!, connectCts!);
                connectTcs!.TrySetResult(false);
                return false;
            }

            bool accepted = false;
            int liveCount = 0;

            lock (slot.Sync)
            {
                if (!IsDisposed
                    && slot.Generation == myGen
                    && !slot.ManuallyDisconnected
                    && !connectCts!.IsCancellationRequested)
                {
                    slot.Session = candidate;
                    slot.DeviceName = displayName;
                    if (ReferenceEquals(slot.InFlightConnect, connectTcs!.Task))
                        slot.InFlightConnect = null;
                    if (ReferenceEquals(slot.ConnectCts, connectCts))
                        slot.ConnectCts = null;
                    accepted = true;
                }
                else
                {
                    if (ReferenceEquals(slot.InFlightConnect, connectTcs!.Task))
                        slot.InFlightConnect = null;
                    if (ReferenceEquals(slot.ConnectCts, connectCts))
                        slot.ConnectCts = null;
                }
            }

            if (!accepted)
            {
                await SafeDisposeSessionAsync(candidate).ConfigureAwait(false);
                connectTcs!.TrySetResult(false);
                return false;
            }

            WireSessionEvents(slot, candidate, myGen);
            liveCount = SessionCount;
            RaiseStatus($"Connected to {displayName} ({liveCount} live).");
            SessionAdded?.Invoke(this, new BleDeviceSessionInfo(key, displayName));
            connectTcs!.TrySetResult(true);
            return true;
        }
        catch
        {
            ClearInFlightConnect(slot, connectTcs!, connectCts!);
            connectTcs!.TrySetResult(false);
            throw;
        }
        finally
        {
            connectCts?.Dispose();
        }
    }

    public async Task DisconnectAsync(string deviceId)
    {
        string key = NormalizeKey(deviceId);
        if (string.IsNullOrEmpty(key) || !_slots.TryGetValue(key, out var slot))
            return;

        string? removedName = null;
        IBleGattSession? sessionToDispose = null;
        CancellationTokenSource? connectCtsToCancel = null;
        CancellationTokenSource? reconnectCtsToCancel = null;
        Task? reconnectWorkerToAwait = null;
        bool hadSessionOrReconnect = false;

        lock (slot.Sync)
        {
            slot.ManuallyDisconnected = true;
            slot.Generation++;

            if (slot.ConnectCts != null)
            {
                connectCtsToCancel = slot.ConnectCts;
                slot.ConnectCts = null;
            }

            if (slot.ReconnectCts != null || slot.ReconnectWorker != null)
            {
                reconnectCtsToCancel = slot.ReconnectCts;
                reconnectWorkerToAwait = slot.ReconnectWorker;
                slot.ReconnectCts = null;
                slot.ReconnectWorker = null;
                removedName = slot.DeviceName;
                hadSessionOrReconnect = true;
            }

            if (slot.Session != null)
            {
                sessionToDispose = slot.Session;
                slot.Session = null;
                removedName = sessionToDispose.DeviceName;
                hadSessionOrReconnect = true;
            }
        }

        if (connectCtsToCancel != null)
        {
            try { connectCtsToCancel.Cancel(); } catch (ObjectDisposedException) { }
        }

        if (reconnectCtsToCancel != null)
        {
            try { reconnectCtsToCancel.Cancel(); } catch (ObjectDisposedException) { }
        }

        if (reconnectWorkerToAwait != null)
        {
            try { await reconnectWorkerToAwait.ConfigureAwait(false); } catch { }
        }

        if (sessionToDispose != null)
        {
            await SafeDisposeSessionAsync(sessionToDispose).ConfigureAwait(false);
        }

        if (hadSessionOrReconnect && removedName != null && !IsDisposed)
        {
            RaiseStatus($"{removedName} disconnected.");
            SessionRemoved?.Invoke(this, new BleDeviceSessionInfo(key, removedName));
        }
    }

    private void WireSessionEvents(DeviceSlot slot, IBleGattSession session, long sessionGen)
    {
        session.BpmReceived += (_, bpm) =>
        {
            if (IsDisposed) return;

            bool valid;
            long seq = 0;
            lock (slot.Sync)
            {
                valid = !IsDisposed
                    && slot.Generation == sessionGen
                    && ReferenceEquals(slot.Session, session);
                if (valid)
                    seq = ++slot.Sequence;
            }
            if (!valid) return;

            HeartRateChanged?.Invoke(this, new HeartRateReading
            {
                Bpm = bpm,
                Connected = true,
                Timestamp = DateTime.UtcNow,
                DeviceId = session.DeviceId,
                DeviceName = session.DeviceName,
                Sequence = seq,
                State = TelemetryStates.Live
            });
        };

        session.DisconnectedUnexpectedly += (_, _) =>
        {
            if (IsDisposed) return;
            TrackBackgroundTask(HandleUnexpectedDisconnectAsync(slot, session, sessionGen));
        };
    }

    private async Task HandleUnexpectedDisconnectAsync(DeviceSlot slot, IBleGattSession lostSession, long expectedGen)
    {
        string key = NormalizeKey(lostSession.DeviceId);
        string name = lostSession.DeviceName;
        bool shouldReconnect;
        CancellationTokenSource? reconnectCts = null;
        long reconnectGen = 0;

        lock (slot.Sync)
        {
            if (IsDisposed
                || slot.Generation != expectedGen
                || !ReferenceEquals(slot.Session, lostSession))
            {
                return;
            }

            slot.Session = null;
            reconnectGen = ++slot.Generation;
            shouldReconnect = AutoReconnect && !slot.ManuallyDisconnected;

            if (shouldReconnect)
            {
                reconnectCts = CancellationTokenSource.CreateLinkedTokenSource(_serviceCts.Token);
                slot.ReconnectCts = reconnectCts;
                slot.DeviceName = name;
            }
        }

        await SafeDisposeSessionAsync(lostSession).ConfigureAwait(false);

        if (IsDisposed)
        {
            reconnectCts?.Dispose();
            return;
        }

        if (!shouldReconnect)
        {
            RaiseStatus($"{name} disconnected unexpectedly.");
            SessionRemoved?.Invoke(this, new BleDeviceSessionInfo(key, name));
            return;
        }

        RaiseStatus($"{name} signal lost — auto-reconnecting…");
        SessionReconnectStateChanged?.Invoke(
            this,
            new SessionReconnectStateEventArgs(key, name, IsReconnecting: true, Attempt: 0, NextRetryDelay: null));

        var worker = Task.Run(() => ReconnectLoopAsync(key, name, slot, reconnectGen, reconnectCts!));
        TrackBackgroundTask(worker);

        lock (slot.Sync)
        {
            if (slot.Generation == reconnectGen && ReferenceEquals(slot.ReconnectCts, reconnectCts))
            {
                slot.ReconnectWorker = worker;
            }
        }
    }

    private async Task ReconnectLoopAsync(
        string deviceId,
        string deviceName,
        DeviceSlot slot,
        long myGen,
        CancellationTokenSource reconnectCts)
    {
        var ct = reconnectCts.Token;
        int attempt = 0;

        try
        {
            while (!ct.IsCancellationRequested && !IsDisposed)
            {
                TimeSpan delay = _backoffPolicy.GetDelay(attempt);
                attempt++;

                if (!IsReconnectStillValid(slot, myGen))
                    return;

                RaiseStatus($"Reconnecting to {deviceName} in {delay.TotalSeconds:0.#}s (attempt {attempt})…");
                SessionReconnectStateChanged?.Invoke(
                    this,
                    new SessionReconnectStateEventArgs(deviceId, deviceName, IsReconnecting: true, Attempt: attempt, NextRetryDelay: delay));

                try
                {
                    await _delayAsync(delay, ct).ConfigureAwait(false);
                }
                catch (OperationCanceledException)
                {
                    return;
                }

                if (ct.IsCancellationRequested || !IsReconnectStillValid(slot, myGen))
                    return;

                IBleGattSession? candidate = null;
                try
                {
                    candidate = await _backend.ConnectAsync(deviceId, deviceName, ct).ConfigureAwait(false);
                }
                catch (OperationCanceledException)
                {
                    return;
                }
                catch
                {
                    candidate = null;
                }

                if (candidate == null)
                    continue;

                bool accepted = false;
                long sessionGen = 0;

                lock (slot.Sync)
                {
                    if (!IsDisposed
                        && slot.Generation == myGen
                        && !slot.ManuallyDisconnected
                        && !ct.IsCancellationRequested)
                    {
                        sessionGen = ++slot.Generation;
                        slot.Session = candidate;
                        slot.DeviceName = deviceName;
                        if (ReferenceEquals(slot.ReconnectCts, reconnectCts))
                        {
                            slot.ReconnectCts = null;
                            slot.ReconnectWorker = null;
                        }
                        accepted = true;
                    }
                }

                if (!accepted)
                {
                    await SafeDisposeSessionAsync(candidate).ConfigureAwait(false);
                    return;
                }

                WireSessionEvents(slot, candidate, sessionGen);
                RaiseStatus($"Reconnected to {deviceName}.");
                SessionReconnectStateChanged?.Invoke(
                    this,
                    new SessionReconnectStateEventArgs(deviceId, deviceName, IsReconnecting: false, Attempt: 0, NextRetryDelay: null));
                return;
            }
        }
        finally
        {
            lock (slot.Sync)
            {
                if (ReferenceEquals(slot.ReconnectCts, reconnectCts))
                {
                    slot.ReconnectCts = null;
                    slot.ReconnectWorker = null;
                }
            }
            reconnectCts.Dispose();
        }
    }

    private bool IsReconnectStillValid(DeviceSlot slot, long expectedGen)
    {
        lock (slot.Sync)
        {
            return !IsDisposed
                && slot.Generation == expectedGen
                && !slot.ManuallyDisconnected;
        }
    }

    private static void ClearInFlightConnect(DeviceSlot slot, TaskCompletionSource<bool> tcs, CancellationTokenSource cts)
    {
        lock (slot.Sync)
        {
            if (ReferenceEquals(slot.InFlightConnect, tcs.Task))
                slot.InFlightConnect = null;
            if (ReferenceEquals(slot.ConnectCts, cts))
                slot.ConnectCts = null;
        }
    }

    private void TrackBackgroundTask(Task task)
    {
        int id = Interlocked.Increment(ref _nextBgTaskId);
        _backgroundTasks[id] = task;
        _ = task.ContinueWith(
            _ => { _backgroundTasks.TryRemove(id, out Task? _); },
            CancellationToken.None,
            TaskContinuationOptions.ExecuteSynchronously,
            TaskScheduler.Default);
    }

    private static async Task SafeDisposeSessionAsync(IBleGattSession session)
    {
        try { await session.DisposeAsync().ConfigureAwait(false); }
        catch { /* best-effort cleanup */ }
    }

    private void RaiseStatus(string message)
    {
        if (!IsDisposed)
            StatusChanged?.Invoke(this, message);
    }

    private void OnBackendStatusMessage(object? sender, string msg) => RaiseStatus(msg);

    private void OnBackendScanStoppedUnexpectedly(object? sender, EventArgs e)
    {
        if (!IsDisposed)
            ScanningStoppedUnexpectedly?.Invoke(this, EventArgs.Empty);
    }

    private void OnBackendAdvertisement(object? sender, BleAdvertisementPacket pkt)
    {
        if (IsDisposed) return;

        string id = NormalizeKey(pkt.DeviceId);
        if (string.IsNullOrEmpty(id)) return;

        string? adName = pkt.LocalName?.Trim();
        string resolvedName;
        bool resolvedHr;
        string? resolvedAddr;

        lock (_adLock)
        {
            bool existed = _adCache.TryGetValue(id, out var prev);
            resolvedHr = pkt.HasHrServiceUuid || (existed && prev.HasHr);
            resolvedAddr = pkt.DisplayAddress ?? (existed ? prev.DisplayAddr : null);

            if (!string.IsNullOrEmpty(adName))
                resolvedName = adName;
            else if (existed && !string.IsNullOrEmpty(prev.Name))
                resolvedName = prev.Name;
            else if (resolvedHr)
                resolvedName = $"BLE HR Sensor ({(id.Length > 8 ? id[..8] : id)})";
            else
                return; // Filter unnamed non-HR background beacons

            _adCache[id] = (resolvedName, resolvedHr, resolvedAddr);
        }

        if (!IsDisposed)
            DeviceDiscovered?.Invoke(this, new BleDeviceInfo(id, resolvedName, pkt.Rssi, resolvedHr, resolvedAddr));
    }

    public async ValueTask DisposeAsync()
    {
        if (Interlocked.Exchange(ref _disposed, 1) != 0)
            return;

        _backend.AdvertisementReceived -= OnBackendAdvertisement;
        _backend.StatusMessage -= OnBackendStatusMessage;
        _backend.ScanStoppedUnexpectedly -= OnBackendScanStoppedUnexpectedly;

        try { _serviceCts.Cancel(); } catch { }

        await StopScanningAsync().ConfigureAwait(false);

        var sessionsToDispose = new List<IBleGattSession>();
        var tasksToAwait = new List<Task>();

        foreach (var slot in _slots.Values)
        {
            CancellationTokenSource? connectCts;
            CancellationTokenSource? reconnectCts;

            lock (slot.Sync)
            {
                slot.ManuallyDisconnected = true;
                slot.Generation++;

                connectCts = slot.ConnectCts;
                slot.ConnectCts = null;

                reconnectCts = slot.ReconnectCts;
                slot.ReconnectCts = null;

                if (slot.ReconnectWorker != null)
                {
                    tasksToAwait.Add(slot.ReconnectWorker);
                    slot.ReconnectWorker = null;
                }

                if (slot.InFlightConnect != null)
                {
                    tasksToAwait.Add(slot.InFlightConnect);
                    slot.InFlightConnect = null;
                }

                if (slot.Session != null)
                {
                    sessionsToDispose.Add(slot.Session);
                    slot.Session = null;
                }
            }

            if (connectCts != null) { try { connectCts.Cancel(); } catch (ObjectDisposedException) { } }
            if (reconnectCts != null) { try { reconnectCts.Cancel(); } catch (ObjectDisposedException) { } }
        }

        tasksToAwait.AddRange(_backgroundTasks.Values);

        if (tasksToAwait.Count > 0)
        {
            try
            {
                await Task.WhenAll(tasksToAwait).WaitAsync(TimeSpan.FromSeconds(5)).ConfigureAwait(false);
            }
            catch { /* cancellation or bounded shutdown timeout */ }
        }

        foreach (var session in sessionsToDispose)
        {
            await SafeDisposeSessionAsync(session).ConfigureAwait(false);
        }

        _slots.Clear();

        try { await _backend.DisposeAsync().ConfigureAwait(false); } catch { }
        _serviceCts.Dispose();
        _scanGate.Dispose();
    }

    private sealed class UnsupportedBleBackend : IBlePlatformBackend
    {
        public string PlatformName => "Unsupported OS";
        public bool IsScanning => false;
        public event EventHandler<BleAdvertisementPacket>? AdvertisementReceived { add { } remove { } }
        public event EventHandler<string>? StatusMessage;
        public event EventHandler? ScanStoppedUnexpectedly { add { } remove { } }

        public Task StartScanningAsync()
        {
            StatusMessage?.Invoke(this, "Bluetooth LE is supported on Windows 10/11, Linux (BlueZ), and macOS.");
            return Task.CompletedTask;
        }
        public Task StopScanningAsync() => Task.CompletedTask;
        public Task<IBleGattSession?> ConnectAsync(string deviceId, string deviceName, CancellationToken ct = default) =>
            Task.FromResult<IBleGattSession?>(null);
        public ValueTask DisposeAsync() => ValueTask.CompletedTask;
    }
}

public record BleDeviceInfo(
    string Id,
    string Name,
    int Rssi,
    bool HasHrService = false,
    string? CustomDisplayAddress = null)
{
    public string DisplayName => string.IsNullOrWhiteSpace(Name) ? $"Unknown ({Id})" : Name;

    public string FormattedAddress => !string.IsNullOrWhiteSpace(CustomDisplayAddress)
        ? CustomDisplayAddress
        : (Id.Length == 12
            ? $"{Id[0..2]}:{Id[2..4]}:{Id[4..6]}:{Id[6..8]}:{Id[8..10]}:{Id[10..12]}"
            : Id);

    public string RssiDisplay => Rssi != 0 ? $"{Rssi} dBm" : "—";

    public int SignalBars => Rssi switch
    {
        0 => 2,
        >= -62 => 4,
        >= -74 => 3,
        >= -86 => 2,
        _ => 1
    };

    public bool IsLikelyHrWatch => HasHrService
        || Name.Contains("Huawei", StringComparison.OrdinalIgnoreCase)
        || Name.Contains("Watch", StringComparison.OrdinalIgnoreCase)
        || Name.Contains("Band", StringComparison.OrdinalIgnoreCase)
        || Name.Contains("Polar", StringComparison.OrdinalIgnoreCase)
        || Name.Contains("TICKR", StringComparison.OrdinalIgnoreCase)
        || Name.Contains("Garmin", StringComparison.OrdinalIgnoreCase)
        || Name.Contains("Coospo", StringComparison.OrdinalIgnoreCase)
        || Name.Contains("HR", StringComparison.OrdinalIgnoreCase);

    public string BadgeText => HasHrService ? "HR 0x180D" : (IsLikelyHrWatch ? "WEARABLE" : "BLE");
}
