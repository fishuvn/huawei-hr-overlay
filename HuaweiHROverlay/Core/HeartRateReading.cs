using System.Text.Json;
using System.Text.Json.Serialization;

namespace HuaweiHROverlay.Core;

public static class TelemetryStates
{
    public const string Disconnected = "disconnected";
    public const string Reconnecting = "reconnecting";
    public const string Waiting = "waiting";
    public const string Stale = "stale";
    public const string Live = "live";
}

/// <summary>
/// Centralized freshness policy shared across desktop UI, HTTP status API, and OBS overlay.
/// </summary>
public static class TelemetryFreshness
{
    public static readonly TimeSpan DefaultStaleThreshold = TimeSpan.FromSeconds(10);

    public static bool IsStale(DateTime? lastReadingUtc, DateTime nowUtc, TimeSpan? threshold = null)
    {
        if (!lastReadingUtc.HasValue) return false;
        var limit = threshold ?? DefaultStaleThreshold;
        return (nowUtc - lastReadingUtc.Value) > limit;
    }

    public static string ResolveState(
        bool connected,
        bool isReconnecting,
        int bpm,
        DateTime? lastReadingUtc,
        DateTime nowUtc,
        TimeSpan? threshold = null)
    {
        if (isReconnecting) return TelemetryStates.Reconnecting;
        if (!connected) return TelemetryStates.Disconnected;
        if (bpm <= 0 || !lastReadingUtc.HasValue) return TelemetryStates.Waiting;
        if (IsStale(lastReadingUtc, nowUtc, threshold)) return TelemetryStates.Stale;
        return TelemetryStates.Live;
    }
}

/// <summary>
/// Represents a single heart rate reading or connection state transition from a BLE device.
/// </summary>
public class HeartRateReading
{
    private static readonly JsonSerializerOptions JsonOptions = new()
    {
        PropertyNamingPolicy = null,
        WriteIndented = false
    };

    public int Bpm { get; set; }
    public bool Connected { get; set; } = true;
    public DateTime Timestamp { get; set; } = DateTime.UtcNow;
    public string DeviceId { get; set; } = string.Empty;
    public string DeviceName { get; set; } = string.Empty;
    public long Sequence { get; set; }
    public string? State { get; set; }

    public string EffectiveState =>
        !string.IsNullOrWhiteSpace(State)
            ? State
            : (!Connected
                ? TelemetryStates.Disconnected
                : (Bpm > 0 ? TelemetryStates.Live : TelemetryStates.Waiting));

    public string ToJson()
    {
        var dto = new HeartRateReadingDto(
            Bpm: Bpm,
            Connected: Connected,
            Timestamp: Timestamp.Kind == DateTimeKind.Utc ? Timestamp.ToString("O") : Timestamp.ToUniversalTime().ToString("O"),
            Id: DeviceId ?? string.Empty,
            Device: DeviceName ?? string.Empty,
            Seq: Sequence,
            State: EffectiveState);

        return JsonSerializer.Serialize(dto, JsonOptions);
    }

    private sealed record HeartRateReadingDto(
        [property: JsonPropertyName("bpm")] int Bpm,
        [property: JsonPropertyName("connected")] bool Connected,
        [property: JsonPropertyName("timestamp")] string Timestamp,
        [property: JsonPropertyName("id")] string Id,
        [property: JsonPropertyName("device")] string Device,
        [property: JsonPropertyName("seq")] long Seq,
        [property: JsonPropertyName("state")] string State);
}

/// <summary>
/// Parses standard Bluetooth SIG GATT Heart Rate Measurement (0x2A37) packets.
/// Shared identically across Windows WinRT, Linux BlueZ, and macOS CoreBluetooth.
/// </summary>
public static class BleHrPacketParser
{
    public static readonly Guid HeartRateServiceUuid = new("0000180d-0000-1000-8000-00805f9b34fb");
    public static readonly Guid HeartRateMeasurementUuid = new("00002a37-0000-1000-8000-00805f9b34fb");

    public static bool TryParseBpm(ReadOnlySpan<byte> payload, out int bpm)
    {
        bpm = 0;
        if (payload.Length < 2) return false;

        byte flags = payload[0];
        if ((flags & 0x01) == 0)
        {
            bpm = payload[1];
        }
        else
        {
            if (payload.Length < 3) return false;
            bpm = payload[1] | (payload[2] << 8);
        }

        return bpm is > 0 and <= 300;
    }
}
