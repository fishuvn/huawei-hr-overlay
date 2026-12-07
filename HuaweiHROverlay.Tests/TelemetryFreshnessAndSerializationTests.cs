using System.Text.Json;
using HuaweiHROverlay.Core;
using HuaweiHROverlay.Tests.Fakes;
using Xunit;

namespace HuaweiHROverlay.Tests;

public sealed class TelemetryFreshnessAndSerializationTests
{
    [Fact]
    public void HeartRateReading_ToJson_SafelyEscapesSpecialCharactersAndIncludesSeqAndState()
    {
        var reading = new HeartRateReading
        {
            Bpm = 132,
            Connected = true,
            Timestamp = new DateTime(2026, 12, 8, 5, 0, 0, DateTimeKind.Utc),
            DeviceId = "A4C138F12345",
            DeviceName = "Watch \"Pro\"\nLine2\\Tab\t❤️",
            Sequence = 42,
            State = TelemetryStates.Live
        };

        string json = reading.ToJson();
        using var doc = JsonDocument.Parse(json);
        var root = doc.RootElement;

        Assert.Equal(132, root.GetProperty("bpm").GetInt32());
        Assert.True(root.GetProperty("connected").GetBoolean());
        Assert.Equal("A4C138F12345", root.GetProperty("id").GetString());
        Assert.Equal("Watch \"Pro\"\nLine2\\Tab\t❤️", root.GetProperty("device").GetString());
        Assert.Equal(42, root.GetProperty("seq").GetInt64());
        Assert.Equal("live", root.GetProperty("state").GetString());
    }

    [Fact]
    public async Task BleHeartRateService_AssignsMonotonicSequencePerDevice()
    {
        var backend = new FakeBlePlatformBackend();
        await using var service = new BleHeartRateService(backend);

        var readings = new List<HeartRateReading>();
        service.HeartRateChanged += (_, r) => readings.Add(r);

        await service.ConnectAsync("DEV1", "Watch 1");
        await service.ConnectAsync("DEV2", "Watch 2");

        var s1 = backend.CreatedSessions.Single(s => s.DeviceId == "DEV1");
        var s2 = backend.CreatedSessions.Single(s => s.DeviceId == "DEV2");

        s1.EmitBpm(70);
        s1.EmitBpm(72);
        s2.EmitBpm(110);
        s1.EmitBpm(75);

        Assert.Equal([1L, 2L, 3L], readings.Where(r => r.DeviceId == "DEV1").Select(r => r.Sequence).ToArray());
        Assert.Equal([1L], readings.Where(r => r.DeviceId == "DEV2").Select(r => r.Sequence).ToArray());
    }

    [Fact]
    public void TelemetryFreshness_ResolvesAllStatesAndBoundary()
    {
        var t0 = new DateTime(2026, 12, 8, 5, 0, 0, DateTimeKind.Utc);
        var threshold = TimeSpan.FromSeconds(10);

        Assert.Equal(TelemetryStates.Disconnected,
            TelemetryFreshness.ResolveState(false, false, 0, null, t0, threshold));
        Assert.Equal(TelemetryStates.Reconnecting,
            TelemetryFreshness.ResolveState(false, true, 0, null, t0, threshold));
        Assert.Equal(TelemetryStates.Waiting,
            TelemetryFreshness.ResolveState(true, false, 0, null, t0, threshold));
        Assert.Equal(TelemetryStates.Live,
            TelemetryFreshness.ResolveState(true, false, 88, t0, t0.AddSeconds(10), threshold));
        Assert.Equal(TelemetryStates.Stale,
            TelemetryFreshness.ResolveState(true, false, 88, t0, t0.AddSeconds(11), threshold));
    }

    [Fact]
    public async Task HttpOverlayServer_StatusSnapshot_TracksFreshnessAndClearsOldBpmOnReconnect()
    {
        var now = new DateTime(2026, 12, 8, 5, 0, 0, DateTimeKind.Utc);
        await using var server = new HttpOverlayServer(
            port: 18764,
            utcNowProvider: () => now,
            staleThreshold: TimeSpan.FromSeconds(10));

        server.UpdateBpm("BAND9", 118, true, "HUAWEI \"Band 9\"", sequence: 1);
        server.UpdateBpm("BAND9", 142, true, "HUAWEI \"Band 9\"", sequence: 2);

        using (var liveDoc = JsonDocument.Parse(server.GetStatusSnapshotJson("BAND9")))
        {
            var r = liveDoc.RootElement;
            Assert.Equal(142, r.GetProperty("bpm").GetInt32());
            Assert.Equal("live", r.GetProperty("state").GetString());
            Assert.False(r.GetProperty("isStale").GetBoolean());
            Assert.Equal(118, r.GetProperty("min").GetInt32());
            Assert.Equal(142, r.GetProperty("max").GetInt32());
            Assert.Equal(2, r.GetProperty("seq").GetInt64());
            Assert.Equal("HUAWEI \"Band 9\"", r.GetProperty("name").GetString());
        }

        // Advance clock past stale threshold -> state becomes stale
        now = now.AddSeconds(12);
        using (var staleDoc = JsonDocument.Parse(server.GetStatusSnapshotJson("BAND9")))
        {
            var r = staleDoc.RootElement;
            Assert.Equal("stale", r.GetProperty("state").GetString());
            Assert.True(r.GetProperty("isStale").GetBoolean());
        }

        // Drop -> reconnecting clears live BPM while keeping min/max
        server.UpdateConnectionState("BAND9", connected: false, isReconnecting: true, "HUAWEI \"Band 9\"");
        using (var recDoc = JsonDocument.Parse(server.GetStatusSnapshotJson("BAND9")))
        {
            var r = recDoc.RootElement;
            Assert.Equal(0, r.GetProperty("bpm").GetInt32());
            Assert.False(r.GetProperty("connected").GetBoolean());
            Assert.Equal("reconnecting", r.GetProperty("state").GetString());
            Assert.Equal(118, r.GetProperty("min").GetInt32());
            Assert.Equal(142, r.GetProperty("max").GetInt32());
        }

        // Reconnected before first fresh pulse -> waiting (NOT old 142 BPM!)
        server.UpdateConnectionState("BAND9", connected: true, isReconnecting: false, "HUAWEI \"Band 9\"");
        using (var waitDoc = JsonDocument.Parse(server.GetStatusSnapshotJson("BAND9")))
        {
            var r = waitDoc.RootElement;
            Assert.Equal(0, r.GetProperty("bpm").GetInt32());
            Assert.True(r.GetProperty("connected").GetBoolean());
            Assert.Equal("waiting", r.GetProperty("state").GetString());
            Assert.Equal(118, r.GetProperty("min").GetInt32());
            Assert.Equal(142, r.GetProperty("max").GetInt32());
        }
    }

    [Fact]
    public void ConnectedDeviceVm_ReconnectClearsLiveBpmWhilePreservingSessionStatsAndDetectsStale()
    {
        var t0 = new DateTime(2026, 12, 8, 5, 0, 0, DateTimeKind.Utc);
        var vm = new ConnectedDeviceVm { Id = "A4C1", Name = "Band 9" };

        vm.ApplyReading(120, t0);
        vm.ApplyReading(140, t0.AddSeconds(1));

        Assert.Equal(140, vm.Bpm);
        Assert.Equal("140", vm.BpmDisplay);
        Assert.Equal(120, vm.MinBpm);
        Assert.Equal(140, vm.MaxBpm);
        Assert.Equal(130, vm.AvgBpm);
        Assert.Equal(2, vm.History.Count);
        Assert.False(vm.IsStale);

        // Stale detection
        Assert.True(vm.RefreshFreshness(t0.AddSeconds(15)));
        Assert.True(vm.IsStale);

        // Signal drop & reconnect must NOT show old 140 BPM as live
        vm.MarkReconnecting();
        Assert.Equal(0, vm.Bpm);
        Assert.Equal("--", vm.BpmDisplay);
        Assert.True(vm.IsReconnecting);

        vm.MarkReconnectedAwaitingPulse();
        Assert.Equal(0, vm.Bpm);
        Assert.Equal("--", vm.BpmDisplay);
        Assert.False(vm.IsReconnecting);
        Assert.Equal(120, vm.MinBpm);
        Assert.Equal(140, vm.MaxBpm);
        Assert.Equal(130, vm.AvgBpm);
        Assert.Equal(2, vm.History.Count);

        // Fresh reading after reconnect restores live BPM
        vm.ApplyReading(128, t0.AddSeconds(20));
        Assert.Equal(128, vm.Bpm);
        Assert.Equal("128", vm.BpmDisplay);
        Assert.False(vm.IsStale);
        Assert.Equal(3, vm.History.Count);
    }
}
