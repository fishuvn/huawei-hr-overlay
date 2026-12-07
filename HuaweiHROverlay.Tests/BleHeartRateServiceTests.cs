using System.Collections.Concurrent;
using HuaweiHROverlay.Core;
using HuaweiHROverlay.Core.Platforms;
using HuaweiHROverlay.Tests.Fakes;
using Xunit;

namespace HuaweiHROverlay.Tests;

public sealed class BleHeartRateServiceTests
{
    [Fact]
    public async Task ConcurrentConnectSameDevice_CoalescesIntoSingleBackendConnect()
    {
        var gate = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
        var backend = new FakeBlePlatformBackend
        {
            ConnectHandler = async (id, name, ct) =>
            {
                await gate.Task.WaitAsync(ct);
                return new FakeBleGattSession(id, name);
            }
        };

        await using var service = new BleHeartRateService(backend);
        int addedCount = 0;
        service.SessionAdded += (_, _) => Interlocked.Increment(ref addedCount);

        var t1 = service.ConnectAsync("AA1122334455", "Watch A");
        var t2 = service.ConnectAsync("aa1122334455", "Watch A");
        var t3 = service.ConnectAsync("AA1122334455", "Watch A");

        gate.TrySetResult(true);
        var results = await Task.WhenAll(t1, t2, t3);

        Assert.All(results, Assert.True);
        Assert.Equal(1, backend.ConnectCallCount);
        Assert.Equal(1, addedCount);
        Assert.Equal(1, service.SessionCount);
    }

    [Fact]
    public async Task MultipleDistinctDevices_ConnectConcurrentlyWithoutBlockingEachOther()
    {
        var dev1Gate = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
        var dev2Entered = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);

        var backend = new FakeBlePlatformBackend
        {
            ConnectHandler = async (id, name, ct) =>
            {
                if (id == "DEV000000001")
                    await dev1Gate.Task.WaitAsync(ct);
                else
                    dev2Entered.TrySetResult(true);
                return new FakeBleGattSession(id, name);
            }
        };

        await using var service = new BleHeartRateService(backend);

        var t1 = service.ConnectAsync("DEV000000001", "Watch 1");
        var t2 = service.ConnectAsync("DEV000000002", "Watch 2");

        // Device 2 must finish even while Device 1 is still pending.
        Assert.True(await t2.WaitAsync(TimeSpan.FromSeconds(2)));
        Assert.True(dev2Entered.Task.IsCompleted);
        Assert.False(t1.IsCompleted);

        dev1Gate.TrySetResult(true);
        Assert.True(await t1.WaitAsync(TimeSpan.FromSeconds(2)));
        Assert.Equal(2, service.SessionCount);
        Assert.True(service.IsConnectedOrReconnecting("DEV000000001"));
        Assert.True(service.IsConnectedOrReconnecting("DEV000000002"));
    }

    [Fact]
    public async Task UnexpectedDisconnect_UsesExponentialBackoffAndResetsAfterReconnect()
    {
        var recordedDelays = new ConcurrentQueue<TimeSpan>();
        int attemptCounter = 0;
        var reconnectedTcs = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
        var reconnectedSecondTimeTcs = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
        int reconnectCount = 0;

        var backend = new FakeBlePlatformBackend
        {
            ConnectHandler = (id, name, ct) =>
            {
                int call = Interlocked.Increment(ref attemptCounter);
                // Call 1: initial connect succeeds
                // Calls 2 & 3: first two reconnect retries fail
                // Call 4: third reconnect retry succeeds
                // Call 5: reconnect after second drop succeeds immediately
                if (call is 2 or 3)
                    return Task.FromResult<IBleGattSession?>(null);

                return Task.FromResult<IBleGattSession?>(new FakeBleGattSession(id, name));
            }
        };

        var policy = new ReconnectBackoffPolicy(
            initialDelay: TimeSpan.FromSeconds(4),
            maxDelay: TimeSpan.FromSeconds(30),
            multiplier: 2.0,
            jitterRatio: 0.0);

        await using var service = new BleHeartRateService(
            backend,
            policy,
            delayAsync: (delay, ct) =>
            {
                recordedDelays.Enqueue(delay);
                ct.ThrowIfCancellationRequested();
                return Task.CompletedTask;
            });

        service.SessionReconnectStateChanged += (_, e) =>
        {
            if (!e.IsReconnecting)
            {
                int n = Interlocked.Increment(ref reconnectCount);
                if (n == 1) reconnectedTcs.TrySetResult(true);
                if (n == 2) reconnectedSecondTimeTcs.TrySetResult(true);
            }
        };

        Assert.True(await service.ConnectAsync("A4C138F12345", "Huawei Band 9"));
        var firstSession = backend.CreatedSessions.Single();

        // First drop -> fails twice, succeeds on 3rd attempt (delays: 4s, 8s, 16s).
        firstSession.SimulateUnexpectedDisconnect();
        await reconnectedTcs.Task.WaitAsync(TimeSpan.FromSeconds(3));

        var delaysAfterFirst = recordedDelays.ToArray();
        Assert.Equal([TimeSpan.FromSeconds(4), TimeSpan.FromSeconds(8), TimeSpan.FromSeconds(16)], delaysAfterFirst);
        Assert.True(firstSession.IsDisposed);

        // Second drop -> backoff must have reset to initial 4s!
        var secondSession = backend.CreatedSessions.First(s => !ReferenceEquals(s, firstSession));
        secondSession.SimulateUnexpectedDisconnect();
        await reconnectedSecondTimeTcs.Task.WaitAsync(TimeSpan.FromSeconds(3));

        var allDelays = recordedDelays.ToArray();
        Assert.Equal(4, allDelays.Length);
        Assert.Equal(TimeSpan.FromSeconds(4), allDelays[3]);
    }

    [Fact]
    public async Task ManualDisconnect_DuringReconnect_PermanentlyStopsLoop()
    {
        var enteredDelay = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
        var delayCancelled = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
        var removedTcs = new TaskCompletionSource<BleDeviceSessionInfo>(TaskCreationOptions.RunContinuationsAsynchronously);

        var backend = new FakeBlePlatformBackend();
        var policy = new ReconnectBackoffPolicy(TimeSpan.FromSeconds(3), TimeSpan.FromSeconds(30), 2.0, 0.0);

        await using var service = new BleHeartRateService(
            backend,
            policy,
            delayAsync: async (_, ct) =>
            {
                enteredDelay.TrySetResult(true);
                try
                {
                    await Task.Delay(Timeout.InfiniteTimeSpan, ct);
                }
                catch (OperationCanceledException)
                {
                    delayCancelled.TrySetResult(true);
                    throw;
                }
            });

        service.SessionRemoved += (_, info) => removedTcs.TrySetResult(info);

        Assert.True(await service.ConnectAsync("BB1122334455", "Watch B"));
        var session = Assert.Single(backend.CreatedSessions);

        session.SimulateUnexpectedDisconnect();
        await enteredDelay.Task.WaitAsync(TimeSpan.FromSeconds(2));
        Assert.True(service.IsConnectedOrReconnecting("BB1122334455"));

        await service.DisconnectAsync("BB1122334455");

        await delayCancelled.Task.WaitAsync(TimeSpan.FromSeconds(2));
        var removed = await removedTcs.Task.WaitAsync(TimeSpan.FromSeconds(2));
        Assert.Equal("BB1122334455", removed.DeviceId);
        Assert.Equal(0, service.SessionCount);
        Assert.False(service.IsConnectedOrReconnecting("BB1122334455"));
        Assert.Equal(1, backend.ConnectCallCount);
    }

    [Fact]
    public async Task ManualDisconnect_MidConnect_DisposesLateArrivingSession()
    {
        var connectStarted = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
        var releaseConnect = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
        FakeBleGattSession? lateSession = null;

        var backend = new FakeBlePlatformBackend
        {
            ConnectHandler = async (id, name, ct) =>
            {
                connectStarted.TrySetResult(true);
                // Intentionally ignore ct to simulate a native backend returning late after cancellation.
                await releaseConnect.Task;
                lateSession = new FakeBleGattSession(id, name);
                return lateSession;
            }
        };

        await using var service = new BleHeartRateService(backend);
        bool addedFired = false;
        service.SessionAdded += (_, _) => addedFired = true;

        var connectTask = service.ConnectAsync("CC1122334455", "Watch C");
        await connectStarted.Task.WaitAsync(TimeSpan.FromSeconds(2));

        await service.DisconnectAsync("CC1122334455");
        releaseConnect.TrySetResult(true);

        bool connected = await connectTask.WaitAsync(TimeSpan.FromSeconds(2));
        Assert.False(connected);
        Assert.False(addedFired);
        Assert.Equal(0, service.SessionCount);
        Assert.NotNull(lateSession);
        Assert.True(lateSession!.IsDisposed);
    }

    [Fact]
    public async Task DisposeAsync_CancelsReconnectAndIgnoresPostDisposalEvents()
    {
        var enteredDelay = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
        var backend = new FakeBlePlatformBackend();
        var service = new BleHeartRateService(
            backend,
            new ReconnectBackoffPolicy(TimeSpan.FromSeconds(3), TimeSpan.FromSeconds(30), 2.0, 0.0),
            delayAsync: async (_, ct) =>
            {
                enteredDelay.TrySetResult(true);
                await Task.Delay(Timeout.InfiniteTimeSpan, ct);
            });

        int bpmAfterDispose = 0;
        service.HeartRateChanged += (_, _) => Interlocked.Increment(ref bpmAfterDispose);

        Assert.True(await service.ConnectAsync("DD1122334455", "Watch D1"));
        Assert.True(await service.ConnectAsync("EE1122334455", "Watch D2"));

        var sessions = backend.CreatedSessions.ToArray();
        var s1 = sessions.Single(s => s.DeviceId == "DD1122334455");
        var s2 = sessions.Single(s => s.DeviceId == "EE1122334455");

        s1.SimulateUnexpectedDisconnect();
        await enteredDelay.Task.WaitAsync(TimeSpan.FromSeconds(2));

        await service.DisposeAsync();

        // Late events after disposal must not fire or throw.
        s2.EmitBpm(105);
        s2.SimulateUnexpectedDisconnect();
        backend.EmitAdvertisement("FF1122334455", "Late Watch", -55, hasHr: true);

        Assert.Equal(0, bpmAfterDispose);
        Assert.True(s1.IsDisposed);
        Assert.True(s2.IsDisposed);
        Assert.True(backend.IsDisposed);
        Assert.Equal(0, service.SessionCount);
    }

    [Fact]
    public async Task AutoReconnectDisabled_RemovesSessionOnUnexpectedDisconnect()
    {
        var backend = new FakeBlePlatformBackend();
        await using var service = new BleHeartRateService(backend) { AutoReconnect = false };

        var removedTcs = new TaskCompletionSource<BleDeviceSessionInfo>(TaskCreationOptions.RunContinuationsAsynchronously);
        service.SessionRemoved += (_, info) => removedTcs.TrySetResult(info);

        Assert.True(await service.ConnectAsync("FF1122334455", "Watch F"));
        var session = Assert.Single(backend.CreatedSessions);

        session.SimulateUnexpectedDisconnect();
        var removed = await removedTcs.Task.WaitAsync(TimeSpan.FromSeconds(2));

        Assert.Equal("FF1122334455", removed.DeviceId);
        Assert.Equal(0, service.SessionCount);
        Assert.True(session.IsDisposed);
    }
}
