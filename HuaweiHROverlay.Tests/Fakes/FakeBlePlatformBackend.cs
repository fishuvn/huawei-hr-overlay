using System.Collections.Concurrent;
using HuaweiHROverlay.Core.Platforms;

namespace HuaweiHROverlay.Tests.Fakes;

public sealed class FakeBleGattSession(string deviceId, string deviceName) : IBleGattSession
{
    private int _disposed;

    public string DeviceId { get; } = deviceId;
    public string DeviceName { get; } = deviceName;
    public bool IsDisposed => Volatile.Read(ref _disposed) != 0;
    public int DisposeCount { get; private set; }

    public event EventHandler<int>? BpmReceived;
    public event EventHandler? DisconnectedUnexpectedly;

    public void EmitBpm(int bpm)
    {
        if (!IsDisposed) BpmReceived?.Invoke(this, bpm);
    }

    public void SimulateUnexpectedDisconnect()
    {
        if (!IsDisposed) DisconnectedUnexpectedly?.Invoke(this, EventArgs.Empty);
    }

    public ValueTask DisposeAsync()
    {
        DisposeCount++;
        Interlocked.Exchange(ref _disposed, 1);
        return ValueTask.CompletedTask;
    }
}

public sealed class FakeBlePlatformBackend : IBlePlatformBackend
{
    private int _connectCalls;

    public string PlatformName => "Fake Test BLE";
    public bool IsScanning { get; private set; }
    public bool IsDisposed { get; private set; }
    public int ConnectCallCount => Volatile.Read(ref _connectCalls);
    public ConcurrentBag<FakeBleGattSession> CreatedSessions { get; } = [];

    public Func<string, string, CancellationToken, Task<IBleGattSession?>>? ConnectHandler { get; set; }

    public event EventHandler<BleAdvertisementPacket>? AdvertisementReceived;
    public event EventHandler<string>? StatusMessage;
    public event EventHandler? ScanStoppedUnexpectedly;

    public Task StartScanningAsync()
    {
        IsScanning = true;
        return Task.CompletedTask;
    }

    public Task StopScanningAsync()
    {
        IsScanning = false;
        return Task.CompletedTask;
    }

    public async Task<IBleGattSession?> ConnectAsync(string deviceId, string deviceName, CancellationToken ct = default)
    {
        Interlocked.Increment(ref _connectCalls);
        ct.ThrowIfCancellationRequested();

        if (ConnectHandler != null)
        {
            var custom = await ConnectHandler(deviceId, deviceName, ct);
            if (custom is FakeBleGattSession fs) CreatedSessions.Add(fs);
            return custom;
        }

        var session = new FakeBleGattSession(deviceId, deviceName);
        CreatedSessions.Add(session);
        return session;
    }

    public void EmitAdvertisement(string id, string? name, int rssi = -60, bool hasHr = true, string? displayAddr = null)
        => AdvertisementReceived?.Invoke(this, new BleAdvertisementPacket(id, name, rssi, hasHr, displayAddr));

    public void EmitStatus(string message) => StatusMessage?.Invoke(this, message);

    public void SimulateScanStoppedUnexpectedly()
    {
        IsScanning = false;
        ScanStoppedUnexpectedly?.Invoke(this, EventArgs.Empty);
    }

    public ValueTask DisposeAsync()
    {
        IsScanning = false;
        IsDisposed = true;
        return ValueTask.CompletedTask;
    }
}
