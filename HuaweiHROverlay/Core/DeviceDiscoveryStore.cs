using System.Collections.ObjectModel;
using HuaweiHROverlay.Core;

namespace HuaweiHROverlay.Core;

/// <summary>
/// Incrementally maintains discovered BLE devices and the filtered UI collection
/// without clearing and rebuilding the visible list on every advertisement.
/// </summary>
public sealed class DeviceDiscoveryStore
{
    private readonly List<DiscoveredDeviceVm> _all = [];
    private readonly Dictionary<string, DiscoveredDeviceVm> _byId = new(StringComparer.OrdinalIgnoreCase);

    public ObservableCollection<DiscoveredDeviceVm> VisibleDevices { get; } = [];
    public int TotalCount => _all.Count;
    public bool HrOnlyFilter { get; private set; }

    /// <summary>
    /// Inserts or updates a discovered device incrementally.
    /// Preserves existing ObservableCollection items and selection across RSSI updates.
    /// </summary>
    public bool Upsert(BleDeviceInfo info, bool isConnected)
    {
        if (_byId.TryGetValue(info.Id, out var existing))
        {
            bool hrClassificationChanged = existing.UpdateFrom(info, isConnected);
            if (!hrClassificationChanged)
                return false;

            if (existing.IsLikelyHrWatch)
            {
                MoveToEndOfHrSection(_all, existing);
                if (VisibleDevices.Contains(existing))
                {
                    MoveToEndOfHrSection(VisibleDevices, existing);
                }
                else
                {
                    InsertIntoVisible(existing);
                }
            }
            else if (HrOnlyFilter)
            {
                VisibleDevices.Remove(existing);
            }

            return true;
        }

        var vm = new DiscoveredDeviceVm(info, isConnected);
        _byId[info.Id] = vm;

        if (vm.IsLikelyHrWatch)
        {
            int insertAt = CountLeadingHrDevices(_all);
            _all.Insert(insertAt, vm);
        }
        else
        {
            _all.Add(vm);
        }

        if (!HrOnlyFilter || vm.IsLikelyHrWatch)
        {
            InsertIntoVisible(vm);
            return true;
        }

        return false;
    }

    public void SetHrOnlyFilter(bool hrOnly)
    {
        if (HrOnlyFilter == hrOnly) return;
        HrOnlyFilter = hrOnly;

        if (hrOnly)
        {
            for (int i = VisibleDevices.Count - 1; i >= 0; i--)
            {
                if (!VisibleDevices[i].IsLikelyHrWatch)
                    VisibleDevices.RemoveAt(i);
            }
        }
        else
        {
            // Incrementally add any hidden devices back at their canonical position.
            for (int i = 0; i < _all.Count; i++)
            {
                var item = _all[i];
                if (i < VisibleDevices.Count && ReferenceEquals(VisibleDevices[i], item))
                    continue;

                int existingIdx = VisibleDevices.IndexOf(item);
                if (existingIdx >= 0)
                    VisibleDevices.Move(existingIdx, i);
                else
                    VisibleDevices.Insert(Math.Min(i, VisibleDevices.Count), item);
            }
        }
    }

    public void SyncConnectionStates(Func<string, bool> isConnected)
    {
        foreach (var vm in _all)
            vm.IsConnected = isConnected(vm.Id);
    }

    public void Clear()
    {
        _all.Clear();
        _byId.Clear();
        VisibleDevices.Clear();
    }

    private void InsertIntoVisible(DiscoveredDeviceVm vm)
    {
        if (vm.IsLikelyHrWatch)
        {
            int insertAt = CountLeadingHrDevices(VisibleDevices);
            VisibleDevices.Insert(insertAt, vm);
        }
        else
        {
            VisibleDevices.Add(vm);
        }
    }

    private static int CountLeadingHrDevices(IList<DiscoveredDeviceVm> list)
    {
        int idx = 0;
        while (idx < list.Count && list[idx].IsLikelyHrWatch)
            idx++;
        return idx;
    }

    private static void MoveToEndOfHrSection(IList<DiscoveredDeviceVm> list, DiscoveredDeviceVm item)
    {
        int oldIdx = list.IndexOf(item);
        if (oldIdx < 0) return;

        int targetIdx = 0;
        for (int i = 0; i < list.Count; i++)
        {
            if (i == oldIdx) continue;
            if (list[i].IsLikelyHrWatch) targetIdx++;
            else break;
        }

        if (oldIdx == targetIdx) return;

        if (list is ObservableCollection<DiscoveredDeviceVm> obs)
        {
            obs.Move(oldIdx, targetIdx);
        }
        else
        {
            list.RemoveAt(oldIdx);
            list.Insert(targetIdx, item);
        }
    }
}
