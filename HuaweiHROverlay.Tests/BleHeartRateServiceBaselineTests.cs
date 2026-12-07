using HuaweiHROverlay.Core;
using HuaweiHROverlay.Tests.Fakes;
using Xunit;

namespace HuaweiHROverlay.Tests;

public sealed class BleHeartRateServiceBaselineTests
{
    [Fact]
    public async Task ConnectAndReceiveBpm_RaisesExpectedEvents()
    {
        var backend = new FakeBlePlatformBackend();
        await using var service = new BleHeartRateService(backend);

        BleDeviceSessionInfo? added = null;
        HeartRateReading? received = null;
        service.SessionAdded += (_, info) => added = info;
        service.HeartRateChanged += (_, r) => received = r;

        bool ok = await service.ConnectAsync("A4C138F12345", "Huawei Band 9");

        Assert.True(ok);
        Assert.NotNull(added);
        Assert.Equal("A4C138F12345", added!.DeviceId);
        Assert.Equal(1, service.SessionCount);

        var session = Assert.Single(backend.CreatedSessions);
        session.EmitBpm(92);

        Assert.NotNull(received);
        Assert.Equal(92, received!.Bpm);
        Assert.Equal("A4C138F12345", received.DeviceId);
        Assert.Equal("Huawei Band 9", received.DeviceName);

        await service.DisconnectAsync("A4C138F12345");
        Assert.Equal(0, service.SessionCount);
        Assert.True(session.IsDisposed);
    }

    [Fact]
    public async Task AdvertisementCache_PreservesNameAndHrFlagAcrossPackets()
    {
        var backend = new FakeBlePlatformBackend();
        await using var service = new BleHeartRateService(backend);

        var discovered = new List<BleDeviceInfo>();
        service.DeviceDiscovered += (_, d) => discovered.Add(d);

        await service.StartScanningAsync();
        backend.EmitAdvertisement("A4C138F12345", "HUAWEI Band 9", -62, hasHr: false);
        backend.EmitAdvertisement("A4C138F12345", null, -58, hasHr: true);

        Assert.Equal(2, discovered.Count);
        Assert.Equal("HUAWEI Band 9", discovered[1].Name);
        Assert.True(discovered[1].HasHrService);
        Assert.Equal(-58, discovered[1].Rssi);
    }
}
