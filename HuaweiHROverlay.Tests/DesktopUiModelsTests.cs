using System.Collections.Specialized;
using HuaweiHROverlay.Core;
using Xunit;

namespace HuaweiHROverlay.Tests;

public sealed class DesktopUiModelsTests
{
    [Fact]
    public void DeviceDiscoveryStore_UpdatesRssiInPlaceWithoutResettingCollection()
    {
        var store = new DeviceDiscoveryStore();
        int resetCount = 0;
        store.VisibleDevices.CollectionChanged += (_, e) =>
        {
            if (e.Action == NotifyCollectionChangedAction.Reset)
                resetCount++;
        };

        store.Upsert(new BleDeviceInfo("AA01", "HUAWEI Band 9", -70, HasHrService: true), false);
        store.Upsert(new BleDeviceInfo("BB02", "Generic Speaker", -60, HasHrService: false), false);

        var watchRef = store.VisibleDevices[0];
        Assert.Equal("AA01", watchRef.Id);
        Assert.Equal(2, store.VisibleDevices.Count);

        var changedProps = new List<string>();
        watchRef.PropertyChanged += (_, e) => changedProps.Add(e.PropertyName ?? "");

        // RSSI update inside same signal-bar bucket should only notify RssiDisplay and NOT reset list.
        store.Upsert(new BleDeviceInfo("AA01", "HUAWEI Band 9", -68, HasHrService: true), false);

        Assert.Equal(0, resetCount);
        Assert.Same(watchRef, store.VisibleDevices[0]);
        Assert.Equal(["RssiDisplay"], changedProps);

        // Identical advertisement emits zero PropertyChanged notifications.
        changedProps.Clear();
        store.Upsert(new BleDeviceInfo("AA01", "HUAWEI Band 9", -68, HasHrService: true), false);
        Assert.Empty(changedProps);
    }

    [Fact]
    public void DeviceDiscoveryStore_HrOnlyFilter_PreservesItemIdentityAndRestoresIncrementally()
    {
        var store = new DeviceDiscoveryStore();
        store.Upsert(new BleDeviceInfo("AA01", "HUAWEI Band 9", -62, HasHrService: true), false);
        store.Upsert(new BleDeviceInfo("BB02", "Random Beacon", -80, HasHrService: false), false);
        var watch = store.VisibleDevices[0];

        store.SetHrOnlyFilter(true);
        Assert.Single(store.VisibleDevices);
        Assert.Same(watch, store.VisibleDevices[0]);

        // Promoting a non-HR device when HR UUID arrives adds it automatically.
        store.Upsert(new BleDeviceInfo("BB02", "Random Beacon", -75, HasHrService: true), false);
        Assert.Equal(2, store.VisibleDevices.Count);

        store.SetHrOnlyFilter(false);
        Assert.Equal(2, store.VisibleDevices.Count);
    }

    [Fact]
    public void ObsOverlayUrlBuilder_BuildsBackwardCompatibleUrls()
    {
        Assert.Equal(
            "http://localhost:8764/",
            ObsOverlayUrlBuilder.Build(new ObsOverlayOptions()));

        Assert.Equal(
            "http://localhost:8764/overlay/A4C138F12345?theme=neon&ecg=0&zone=0&stats=1&name=1&autohide=1",
            ObsOverlayUrlBuilder.Build(new ObsOverlayOptions(
                DeviceId: "A4C138F12345",
                Theme: "neon",
                ShowWaveform: false,
                ShowZone: false,
                ShowStats: true,
                ShowName: true,
                AutoHideOffline: true)));
    }

    [Fact]
    public void HeartRateSimulator_ProducesBoundedLiveReadingsWithMonotonicSequence()
    {
        var sim = new HeartRateSimulator(initialBpm: 80, rng: new Random(12345));
        long prevSeq = 0;

        for (int i = 0; i < 30; i++)
        {
            var r = sim.NextReading();
            Assert.InRange(r.Bpm, 54, 182);
            Assert.True(r.Connected);
            Assert.Equal(TelemetryStates.Live, r.State);
            Assert.Equal(prevSeq + 1, r.Sequence);
            prevSeq = r.Sequence;
        }
    }
}
