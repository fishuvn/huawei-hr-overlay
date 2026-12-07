namespace HuaweiHROverlay.Core;

/// <summary>
/// Generates realistic synthetic heart rate readings for OBS overlay testing without a physical watch.
/// </summary>
public sealed class HeartRateSimulator
{
    public const string DeviceId = "SIM";
    public const string DeviceName = "Simulator";

    private readonly Random _rng;
    private int _bpm;
    private int _direction = 1;
    private long _sequence;

    public int CurrentBpm => _bpm;

    public HeartRateSimulator(int initialBpm = 76, Random? rng = null)
    {
        _bpm = Math.Clamp(initialBpm, 54, 182);
        _rng = rng ?? new Random();
    }

    public HeartRateReading NextReading(DateTime? timestampUtc = null)
    {
        _bpm += _direction * _rng.Next(1, 5);
        if (_bpm >= 166 || _rng.Next(0, 9) == 0) _direction = -1;
        if (_bpm <= 58 || _rng.Next(0, 9) == 0) _direction = 1;
        _bpm = Math.Clamp(_bpm, 54, 182);

        return new HeartRateReading
        {
            Bpm = _bpm,
            Connected = true,
            Timestamp = timestampUtc ?? DateTime.UtcNow,
            DeviceId = DeviceId,
            DeviceName = DeviceName,
            Sequence = ++_sequence,
            State = TelemetryStates.Live
        };
    }
}
