using System.ComponentModel;
using Avalonia.Media;
using HuaweiHROverlay.Core;

namespace HuaweiHROverlay;

public sealed class ConnectedDeviceVm : INotifyPropertyChanged
{
    private static readonly IBrush HeroBorderBrush = new SolidColorBrush(Color.FromArgb(0x70, 0x38, 0xBD, 0xF8));
    private static readonly IBrush DefaultBorderBrush = new SolidColorBrush(Color.FromRgb(0x24, 0x2A, 0x3E));
    private static readonly IBrush DotWarnBrush = new SolidColorBrush(Color.FromRgb(0xF5, 0x9E, 0x0B));
    private static readonly IBrush DotLiveBrush = new SolidColorBrush(Color.FromRgb(0x22, 0xC5, 0x5E));
    private static readonly IBrush DotWaitingBrush = new SolidColorBrush(Color.FromRgb(0x38, 0xBD, 0xF8));
    private static readonly IBrush StaleBpmBrush = new SolidColorBrush(Color.FromRgb(0x94, 0xA3, 0xB8));

    private static readonly IBrush ZoneNoSignalBrush = new SolidColorBrush(Color.FromRgb(0x94, 0xA3, 0xB8));
    private static readonly IBrush ZoneRestBrush = new SolidColorBrush(Color.FromRgb(0x38, 0xBD, 0xF8));
    private static readonly IBrush ZoneFatBurnBrush = new SolidColorBrush(Color.FromRgb(0x34, 0xD3, 0x99));
    private static readonly IBrush ZoneCardioBrush = new SolidColorBrush(Color.FromRgb(0xFB, 0xBF, 0x24));
    private static readonly IBrush ZonePeakBrush = new SolidColorBrush(Color.FromRgb(0xFF, 0x47, 0x66));

    private int _bpm;
    private bool _isReconnecting;
    private bool _isStale;
    private bool _isHero;
    private string _copyButtonLabel = "Copy URL";
    private long _sumBpm;
    private int _sampleCount;
    private DateTime? _lastReadingUtc;

    public string Id { get; init; } = "";
    public string Name { get; init; } = "";
    public bool IsSimulated { get; init; }
    public List<int> History { get; } = new(60);

    public int MinBpm { get; private set; }
    public int MaxBpm { get; private set; }
    public int AvgBpm => _sampleCount > 0 ? (int)Math.Round((double)_sumBpm / _sampleCount) : 0;
    public DateTime? LastReadingUtc => _lastReadingUtc;
    public bool IsStale => _isStale;

    public string TelemetryState => TelemetryFreshness.ResolveState(
        connected: !_isReconnecting,
        isReconnecting: _isReconnecting,
        bpm: _bpm,
        lastReadingUtc: _lastReadingUtc,
        nowUtc: _isStale && _lastReadingUtc.HasValue
            ? _lastReadingUtc.Value + TelemetryFreshness.DefaultStaleThreshold + TimeSpan.FromSeconds(1)
            : DateTime.UtcNow);

    public int Bpm
    {
        get => _bpm;
        set => ApplyReading(value, DateTime.UtcNow);
    }

    public void ApplyReading(int bpm, DateTime timestampUtc)
    {
        bool prevReconnecting = _isReconnecting;
        bool prevStale = _isStale;
        string prevDisplay = BpmDisplay;
        string prevSubtitle = SubtitleText;
        IBrush prevDot = StateDotBrush;
        IBrush prevBpmBrush = BpmBrush;

        _bpm = bpm;
        _isReconnecting = false;
        _isStale = false;

        if (bpm > 0)
        {
            _lastReadingUtc = timestampUtc;
            MinBpm = MinBpm == 0 ? bpm : Math.Min(MinBpm, bpm);
            MaxBpm = Math.Max(MaxBpm, bpm);
            _sumBpm += bpm;
            _sampleCount++;
            if (History.Count >= 45) History.RemoveAt(0);
            History.Add(bpm);
        }
        else
        {
            _lastReadingUtc = null;
        }

        Notify(nameof(Bpm));
        if (!string.Equals(prevDisplay, BpmDisplay, StringComparison.Ordinal))
            Notify(nameof(BpmDisplay));
        if (!ReferenceEquals(prevBpmBrush, BpmBrush))
            Notify(nameof(BpmBrush));
        if (!string.Equals(prevSubtitle, SubtitleText, StringComparison.Ordinal))
            Notify(nameof(SubtitleText));
        if (!ReferenceEquals(prevDot, StateDotBrush))
            Notify(nameof(StateDotBrush));
        if (prevReconnecting != _isReconnecting)
            Notify(nameof(IsReconnecting));
        if (prevStale != _isStale)
            Notify(nameof(IsStale));
    }

    /// <summary>
    /// Clears the live BPM display while preserving Min/Avg/Max/History when signal drops.
    /// </summary>
    public void MarkReconnecting()
    {
        _isReconnecting = true;
        _isStale = false;
        _bpm = 0;
        _lastReadingUtc = null;
        Notify(nameof(IsReconnecting));
        Notify(nameof(IsStale));
        Notify(nameof(Bpm));
        Notify(nameof(BpmDisplay));
        Notify(nameof(BpmBrush));
        Notify(nameof(SubtitleText));
        Notify(nameof(StateDotBrush));
    }

    /// <summary>
    /// Transitions from reconnecting to connected-waiting without showing stale pre-drop BPM as live.
    /// </summary>
    public void MarkReconnectedAwaitingPulse()
    {
        _isReconnecting = false;
        _isStale = false;
        _bpm = 0;
        _lastReadingUtc = null;
        Notify(nameof(IsReconnecting));
        Notify(nameof(IsStale));
        Notify(nameof(Bpm));
        Notify(nameof(BpmDisplay));
        Notify(nameof(BpmBrush));
        Notify(nameof(SubtitleText));
        Notify(nameof(StateDotBrush));
    }

    /// <summary>
    /// Evaluates whether the last live reading has gone stale. Returns true when state changed.
    /// </summary>
    public bool RefreshFreshness(DateTime nowUtc, TimeSpan? threshold = null)
    {
        bool staleNow = !_isReconnecting
            && _bpm > 0
            && TelemetryFreshness.IsStale(_lastReadingUtc, nowUtc, threshold);

        if (_isStale == staleNow) return false;
        _isStale = staleNow;
        Notify(nameof(IsStale));
        Notify(nameof(SubtitleText));
        Notify(nameof(StateDotBrush));
        Notify(nameof(BpmBrush));
        return true;
    }

    public bool IsReconnecting
    {
        get => _isReconnecting;
        set
        {
            if (value) MarkReconnecting();
            else MarkReconnectedAwaitingPulse();
        }
    }

    public bool IsHero
    {
        get => _isHero;
        set
        {
            if (_isHero == value) return;
            _isHero = value;
            Notify(nameof(IsHero));
            Notify(nameof(RowBorderBrush));
        }
    }

    public string CopyButtonLabel
    {
        get => _copyButtonLabel;
        set
        {
            if (_copyButtonLabel == value) return;
            _copyButtonLabel = value;
            Notify(nameof(CopyButtonLabel));
        }
    }

    public string BpmDisplay => (!_isReconnecting && _bpm > 0) ? _bpm.ToString() : "--";

    public string SubtitleText => _isReconnecting
        ? $"ID {Id}  ·  Signal lost — reconnecting…"
        : (_isStale
            ? $"ID {Id}  ·  Signal stale — waiting for fresh pulse…"
            : (_bpm <= 0
                ? $"ID {Id}  ·  Connected — awaiting pulse…"
                : (IsSimulated ? "Simulated HR stream  ·  ID SIM" : $"ID {Id}  ·  Streaming live")));

    public IBrush RowBorderBrush => _isHero ? HeroBorderBrush : DefaultBorderBrush;

    public IBrush StateDotBrush => _isReconnecting || _isStale
        ? DotWarnBrush
        : (_bpm > 0 ? DotLiveBrush : DotWaitingBrush);

    public IBrush BpmBrush => _isStale ? StaleBpmBrush : GetZoneBrush(_bpm);

    public void ResetStats()
    {
        MinBpm = _bpm > 0 ? _bpm : 0;
        MaxBpm = _bpm > 0 ? _bpm : 0;
        _sumBpm = _bpm > 0 ? _bpm : 0;
        _sampleCount = _bpm > 0 ? 1 : 0;
        History.Clear();
        if (_bpm > 0) History.Add(_bpm);
    }

    internal static (string Name, Color Color) GetZoneDetails(int bpm) => bpm switch
    {
        <= 0  => ("No signal",     Color.FromRgb(0x94, 0xA3, 0xB8)),
        < 100 => ("Rest Zone",     Color.FromRgb(0x38, 0xBD, 0xF8)),
        < 130 => ("Fat Burn Zone", Color.FromRgb(0x34, 0xD3, 0x99)),
        < 160 => ("Cardio Zone",   Color.FromRgb(0xFB, 0xBF, 0x24)),
        _     => ("Peak Zone",     Color.FromRgb(0xFF, 0x47, 0x66))
    };

    internal static IBrush GetZoneBrush(int bpm) => bpm switch
    {
        <= 0  => ZoneNoSignalBrush,
        < 100 => ZoneRestBrush,
        < 130 => ZoneFatBurnBrush,
        < 160 => ZoneCardioBrush,
        _     => ZonePeakBrush
    };

    private void Notify(string prop) => PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(prop));
    public event PropertyChangedEventHandler? PropertyChanged;
}
