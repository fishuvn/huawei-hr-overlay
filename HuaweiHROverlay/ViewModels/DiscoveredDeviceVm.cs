using System.ComponentModel;
using Avalonia.Media;
using HuaweiHROverlay.Core;

namespace HuaweiHROverlay;

public sealed class DiscoveredDeviceVm : INotifyPropertyChanged
{
    private static readonly IBrush HrBadgeBg = new SolidColorBrush(Color.FromArgb(0x30, 0xFF, 0x3B, 0x5C));
    private static readonly IBrush DefaultBadgeBg = new SolidColorBrush(Color.FromRgb(0x1D, 0x22, 0x34));
    private static readonly IBrush HrBadgeFg = new SolidColorBrush(Color.FromRgb(0xFF, 0x85, 0x9B));
    private static readonly IBrush DefaultBadgeFg = new SolidColorBrush(Color.FromRgb(0xB6, 0xC0, 0xD6));
    private static readonly IBrush SignalGoodBrush = new SolidColorBrush(Color.FromRgb(0x22, 0xC5, 0x5E));
    private static readonly IBrush SignalFairBrush = new SolidColorBrush(Color.FromRgb(0xFB, 0xBF, 0x24));
    private static readonly IBrush SignalWeakBrush = new SolidColorBrush(Color.FromRgb(0x94, 0xA3, 0xB8));

    private BleDeviceInfo _info;
    private bool _isConnected;

    public DiscoveredDeviceVm(BleDeviceInfo info, bool isConnected)
    {
        _info = info;
        _isConnected = isConnected;
    }

    public string Id => _info.Id;
    public string DisplayName => _info.DisplayName;
    public bool IsLikelyHrWatch => _info.IsLikelyHrWatch;
    public bool HasHrService => _info.HasHrService;
    public int Rssi => _info.Rssi;
    public string RssiDisplay => _info.RssiDisplay;
    public string BadgeText => _info.BadgeText;
    public string AddressSubtitle => $"{_info.FormattedAddress}  ·  ID {_info.Id}";

    public string SignalLabel => _info.SignalBars switch
    {
        4 => "Strong signal",
        3 => "Good signal",
        2 => "Fair signal",
        _ => "Weak signal"
    };

    public IBrush BadgeBgBrush => _info.HasHrService ? HrBadgeBg : DefaultBadgeBg;
    public IBrush BadgeFgBrush => _info.HasHrService ? HrBadgeFg : DefaultBadgeFg;

    public IBrush SignalBrush => _info.SignalBars switch
    {
        >= 3 => SignalGoodBrush,
        2    => SignalFairBrush,
        _    => SignalWeakBrush
    };

    public bool IsConnected
    {
        get => _isConnected;
        set
        {
            if (_isConnected == value) return;
            _isConnected = value;
            Notify(nameof(IsConnected));
        }
    }

    /// <summary>
    /// Updates device metadata and raises PropertyChanged only for properties whose values actually changed.
    /// Returns true if HR-watch classification changed.
    /// </summary>
    public bool UpdateFrom(BleDeviceInfo updated, bool isConnected)
    {
        var prev = _info;
        bool prevConnected = _isConnected;

        string prevDisplayName = prev.DisplayName;
        string prevRssiDisplay = prev.RssiDisplay;
        int prevSignalBars = prev.SignalBars;
        string prevBadgeText = prev.BadgeText;
        bool prevHasHr = prev.HasHrService;
        bool prevLikelyHr = prev.IsLikelyHrWatch;
        string prevAddressSubtitle = AddressSubtitle;

        _info = updated;
        _isConnected = isConnected;

        if (!string.Equals(prevDisplayName, updated.DisplayName, StringComparison.Ordinal))
            Notify(nameof(DisplayName));
        if (!string.Equals(prevAddressSubtitle, AddressSubtitle, StringComparison.Ordinal))
            Notify(nameof(AddressSubtitle));
        if (!string.Equals(prevRssiDisplay, updated.RssiDisplay, StringComparison.Ordinal))
            Notify(nameof(RssiDisplay));
        if (prevSignalBars != updated.SignalBars)
        {
            Notify(nameof(SignalLabel));
            Notify(nameof(SignalBrush));
        }
        if (!string.Equals(prevBadgeText, updated.BadgeText, StringComparison.Ordinal))
            Notify(nameof(BadgeText));
        if (prevHasHr != updated.HasHrService)
        {
            Notify(nameof(BadgeBgBrush));
            Notify(nameof(BadgeFgBrush));
        }
        if (prevConnected != isConnected)
            Notify(nameof(IsConnected));

        return prevLikelyHr != updated.IsLikelyHrWatch;
    }

    private void Notify(string prop) => PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(prop));
    public event PropertyChangedEventHandler? PropertyChanged;
}
