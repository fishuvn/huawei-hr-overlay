using System.Net;
using System.Reflection;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;
using System.Text.RegularExpressions;

namespace HuaweiHROverlay.Core;

/// <summary>
/// Simple HTTP server that serves the OBS overlay HTML page and telemetry status JSON.
///
/// Endpoints:
///   GET /                 -> overlay.html showing the most recent active device
///   GET /overlay/&lt;ID&gt;    -> overlay.html locked to one device
///   GET /status           -> JSON telemetry snapshot for the most recent active device
///   GET /status?device=ID -> JSON telemetry snapshot for one device
/// </summary>
public class HttpOverlayServer : IAsyncDisposable
{
    private sealed record DeviceSnapshot(
        int Bpm,
        bool Connected,
        bool IsReconnecting,
        string Name,
        int MinBpm,
        int MaxBpm,
        DateTime UpdatedAtUtc,
        DateTime? LastReadingUtc,
        long Sequence);

    private sealed record TelemetryStatusDto(
        [property: JsonPropertyName("bpm")] int Bpm,
        [property: JsonPropertyName("connected")] bool Connected,
        [property: JsonPropertyName("device")] string Device,
        [property: JsonPropertyName("name")] string Name,
        [property: JsonPropertyName("min")] int Min,
        [property: JsonPropertyName("max")] int Max,
        [property: JsonPropertyName("version")] string Version,
        [property: JsonPropertyName("seq")] long Seq,
        [property: JsonPropertyName("state")] string State,
        [property: JsonPropertyName("isStale")] bool IsStale,
        [property: JsonPropertyName("lastReadingUtc")] string? LastReadingUtc);

    private static readonly JsonSerializerOptions JsonOptions = new()
    {
        PropertyNamingPolicy = null,
        WriteIndented = false
    };

    private HttpListener? _listener;
    private readonly object _stateLock = new();
    private readonly Dictionary<string, DeviceSnapshot> _devices = new(StringComparer.OrdinalIgnoreCase);
    private readonly Func<DateTime> _utcNow;
    private readonly TimeSpan _staleThreshold;
    private CancellationTokenSource? _cts;
    private Task? _serveLoop;
    private string _cachedHtml = string.Empty;
    private readonly string _version = GitHubUpdateService.GetCurrentVersionString();

    public const int Port = 8764;
    public int ListeningPort { get; }
    public bool IsIpv4LiteralBound { get; private set; }
    public string OverlayUrl => $"http://localhost:{ListeningPort}/";

    public HttpOverlayServer(
        int port = Port,
        Func<DateTime>? utcNowProvider = null,
        TimeSpan? staleThreshold = null)
    {
        ListeningPort = port;
        _utcNow = utcNowProvider ?? (() => DateTime.UtcNow);
        _staleThreshold = staleThreshold ?? TelemetryFreshness.DefaultStaleThreshold;
    }

    public void Start()
    {
        _cachedHtml = LoadEmbeddedOverlay();
        _cts = new CancellationTokenSource();
        _listener = LocalServerSecurity.StartLoopbackListener(ListeningPort, out bool boundIpv4);
        IsIpv4LiteralBound = boundIpv4;
        _serveLoop = ServeLoopAsync(_cts.Token);
    }

    public void UpdateBpm(string deviceId, int bpm, bool connected, string? deviceName = null, long? sequence = null)
    {
        if (string.IsNullOrWhiteSpace(deviceId)) return;

        string key = deviceId.Trim().ToUpperInvariant();
        DateTime now = _utcNow();

        lock (_stateLock)
        {
            bool existed = _devices.TryGetValue(key, out var prev);
            string resolvedName = !string.IsNullOrWhiteSpace(deviceName)
                ? deviceName.Trim()
                : (existed ? prev!.Name : key);

            int min = existed ? prev!.MinBpm : 0;
            int max = existed ? prev!.MaxBpm : 0;
            DateTime? lastReadingUtc = existed ? prev!.LastReadingUtc : null;

            if (connected && bpm > 0)
            {
                min = min == 0 ? bpm : Math.Min(min, bpm);
                max = Math.Max(max, bpm);
                lastReadingUtc = now;
            }
            else if (!connected || bpm <= 0)
            {
                lastReadingUtc = null;
            }

            long seq = sequence ?? ((existed ? prev!.Sequence : 0) + 1);

            _devices[key] = new DeviceSnapshot(
                Bpm: connected && bpm > 0 ? bpm : 0,
                Connected: connected,
                IsReconnecting: false,
                Name: resolvedName,
                MinBpm: min,
                MaxBpm: max,
                UpdatedAtUtc: now,
                LastReadingUtc: lastReadingUtc,
                Sequence: seq);
        }
    }

    public void UpdateConnectionState(
        string deviceId,
        bool connected,
        bool isReconnecting,
        string? deviceName = null,
        long? sequence = null)
    {
        if (string.IsNullOrWhiteSpace(deviceId)) return;

        string key = deviceId.Trim().ToUpperInvariant();
        DateTime now = _utcNow();

        lock (_stateLock)
        {
            bool existed = _devices.TryGetValue(key, out var prev);
            string resolvedName = !string.IsNullOrWhiteSpace(deviceName)
                ? deviceName.Trim()
                : (existed ? prev!.Name : key);

            int min = existed ? prev!.MinBpm : 0;
            int max = existed ? prev!.MaxBpm : 0;
            long seq = sequence ?? ((existed ? prev!.Sequence : 0) + 1);

            // Clearing Bpm and LastReadingUtc ensures reconnecting/waiting devices never present old BPM as live.
            _devices[key] = new DeviceSnapshot(
                Bpm: 0,
                Connected: connected && !isReconnecting,
                IsReconnecting: isReconnecting,
                Name: resolvedName,
                MinBpm: min,
                MaxBpm: max,
                UpdatedAtUtc: now,
                LastReadingUtc: null,
                Sequence: seq);
        }
    }

    public string GetStatusSnapshotJson(string? deviceId = null) =>
        StatusJson(string.IsNullOrWhiteSpace(deviceId) ? null : deviceId.Trim().ToUpperInvariant());

    private async Task ServeLoopAsync(CancellationToken ct)
    {
        var listener = _listener;
        if (listener == null) return;

        while (!ct.IsCancellationRequested)
        {
            HttpListenerContext ctx;
            try { ctx = await listener.GetContextAsync().ConfigureAwait(false); }
            catch { break; }

            _ = Task.Run(() => HandleRequest(ctx), ct);
        }
    }

    private void HandleRequest(HttpListenerContext ctx)
    {
        try
        {
            if (!LocalServerSecurity.IsLoopbackRemoteEndpoint(ctx.Request.RemoteEndPoint?.Address))
            {
                WriteResponse(ctx, 403, "application/json; charset=utf-8", "{\"error\":\"Loopback access only.\"}");
                return;
            }

            ctx.Response.Headers.Add("Cache-Control", "no-store");
            ctx.Response.Headers.Add("X-Content-Type-Options", "nosniff");
            ctx.Response.Headers.Add("Referrer-Policy", "no-referrer");

            // Never send wildcard CORS (*). Only echo exact validated local overlay origin.
            string? origin = ctx.Request.Headers["Origin"];
            bool hasOrigin = !string.IsNullOrWhiteSpace(origin);
            bool originAllowed = LocalServerSecurity.IsAllowedOrigin(origin, ListeningPort, allowMissingOrigin: true);
            if (hasOrigin && originAllowed)
            {
                ctx.Response.Headers.Add("Access-Control-Allow-Origin", origin!.Trim());
                ctx.Response.Headers.Add("Vary", "Origin");
            }

            string method = ctx.Request.HttpMethod;
            if (string.Equals(method, "OPTIONS", StringComparison.OrdinalIgnoreCase))
            {
                if (!hasOrigin || !originAllowed)
                {
                    WriteResponse(ctx, 403, "application/json; charset=utf-8", "{\"error\":\"Origin not allowed.\"}");
                    return;
                }
                ctx.Response.Headers.Add("Access-Control-Allow-Methods", "GET, HEAD");
                ctx.Response.StatusCode = 204;
                return;
            }

            if (!string.Equals(method, "GET", StringComparison.OrdinalIgnoreCase)
                && !string.Equals(method, "HEAD", StringComparison.OrdinalIgnoreCase))
            {
                ctx.Response.Headers.Add("Allow", "GET, HEAD");
                WriteResponse(ctx, 405, "application/json; charset=utf-8", "{\"error\":\"Method not allowed.\"}");
                return;
            }

            bool isHead = string.Equals(method, "HEAD", StringComparison.OrdinalIgnoreCase);
            string path = ctx.Request.Url?.AbsolutePath ?? "/";

            if (string.Equals(path, "/status", StringComparison.OrdinalIgnoreCase))
            {
                if (!TryGetValidatedDeviceQuery(ctx, out string? deviceId, out bool invalid))
                {
                    WriteResponse(ctx, 400, "application/json; charset=utf-8", "{\"error\":\"Invalid device identifier.\"}", isHead);
                    return;
                }

                WriteResponse(ctx, 200, "application/json; charset=utf-8", StatusJson(deviceId), isHead);
                return;
            }

            if (path == "/" || string.Equals(path, "/index.html", StringComparison.OrdinalIgnoreCase))
            {
                WriteResponse(ctx, 200, "text/html; charset=utf-8", _cachedHtml, isHead);
                return;
            }

            if (path.StartsWith("/overlay/", StringComparison.OrdinalIgnoreCase))
            {
                string rawId = Uri.UnescapeDataString(path["/overlay/".Length..]);
                if (!LocalServerSecurity.TryValidateDeviceId(rawId, out _))
                {
                    WriteResponse(ctx, 400, "application/json; charset=utf-8", "{\"error\":\"Invalid device identifier.\"}", isHead);
                    return;
                }

                WriteResponse(ctx, 200, "text/html; charset=utf-8", _cachedHtml, isHead);
                return;
            }

            if (string.Equals(path, "/favicon.ico", StringComparison.OrdinalIgnoreCase))
            {
                ctx.Response.StatusCode = 204;
                return;
            }

            WriteResponse(ctx, 404, "application/json; charset=utf-8", "{\"error\":\"Not found.\"}", isHead);
        }
        catch
        {
            // Never leak internal exception details to HTTP clients.
            try
            {
                WriteResponse(ctx, 500, "application/json; charset=utf-8", "{\"error\":\"Internal server error.\"}");
            }
            catch { }
        }
        finally
        {
            try { ctx.Response.Close(); } catch { }
        }
    }

    private string StatusJson(string? deviceId)
    {
        DateTime now = _utcNow();

        lock (_stateLock)
        {
            if (deviceId != null)
            {
                if (_devices.TryGetValue(deviceId, out var d))
                {
                    return SerializeSnapshot(deviceId, d, now);
                }

                return SerializeDto(new TelemetryStatusDto(
                    Bpm: 0,
                    Connected: false,
                    Device: deviceId,
                    Name: string.Empty,
                    Min: 0,
                    Max: 0,
                    Version: _version,
                    Seq: 0,
                    State: TelemetryStates.Disconnected,
                    IsStale: false,
                    LastReadingUtc: null));
            }

            // Pick the most recently updated live/connected device first, then reconnecting devices.
            var activeWithReading = _devices
                .Where(kv => kv.Value.Connected && kv.Value.Bpm > 0)
                .OrderByDescending(kv => kv.Value.UpdatedAtUtc)
                .FirstOrDefault();

            if (activeWithReading.Key != null)
                return SerializeSnapshot(activeWithReading.Key, activeWithReading.Value, now);

            var activeConnected = _devices
                .Where(kv => kv.Value.Connected)
                .OrderByDescending(kv => kv.Value.UpdatedAtUtc)
                .FirstOrDefault();

            if (activeConnected.Key != null)
                return SerializeSnapshot(activeConnected.Key, activeConnected.Value, now);

            var reconnecting = _devices
                .Where(kv => kv.Value.IsReconnecting)
                .OrderByDescending(kv => kv.Value.UpdatedAtUtc)
                .FirstOrDefault();

            if (reconnecting.Key != null)
                return SerializeSnapshot(reconnecting.Key, reconnecting.Value, now);

            return SerializeDto(new TelemetryStatusDto(
                Bpm: 0,
                Connected: false,
                Device: string.Empty,
                Name: string.Empty,
                Min: 0,
                Max: 0,
                Version: _version,
                Seq: 0,
                State: TelemetryStates.Disconnected,
                IsStale: false,
                LastReadingUtc: null));
        }
    }

    private string SerializeSnapshot(string id, DeviceSnapshot d, DateTime now)
    {
        string state = TelemetryFreshness.ResolveState(
            connected: d.Connected,
            isReconnecting: d.IsReconnecting,
            bpm: d.Bpm,
            lastReadingUtc: d.LastReadingUtc,
            nowUtc: now,
            threshold: _staleThreshold);

        bool isStale = state == TelemetryStates.Stale;
        string? lastReadingIso = d.LastReadingUtc?.ToUniversalTime().ToString("O");

        return SerializeDto(new TelemetryStatusDto(
            Bpm: d.Bpm,
            Connected: d.Connected,
            Device: id,
            Name: d.Name,
            Min: d.MinBpm,
            Max: d.MaxBpm,
            Version: _version,
            Seq: d.Sequence,
            State: state,
            IsStale: isStale,
            LastReadingUtc: lastReadingIso));
    }

    private static string SerializeDto(TelemetryStatusDto dto) =>
        JsonSerializer.Serialize(dto, JsonOptions);

    private static bool TryGetValidatedDeviceQuery(HttpListenerContext ctx, out string? deviceId, out bool invalid)
    {
        deviceId = null;
        invalid = false;
        var query = ctx.Request.Url?.Query;
        if (string.IsNullOrEmpty(query)) return true;

        var m = Regex.Match(query, @"(?:^|[?&])device=([^&]*)", RegexOptions.IgnoreCase);
        if (!m.Success) return true;

        string decoded;
        try { decoded = Uri.UnescapeDataString(m.Groups[1].Value); }
        catch
        {
            invalid = true;
            return false;
        }

        if (!LocalServerSecurity.TryValidateDeviceId(decoded, out string normalized))
        {
            invalid = true;
            return false;
        }

        deviceId = normalized;
        return true;
    }

    private static void WriteResponse(HttpListenerContext ctx, int statusCode, string contentType, string body, bool headOnly = false)
    {
        var bytes = Encoding.UTF8.GetBytes(body);
        ctx.Response.StatusCode = statusCode;
        ctx.Response.ContentType = contentType;
        ctx.Response.ContentLength64 = bytes.Length;
        if (!headOnly)
            ctx.Response.OutputStream.Write(bytes, 0, bytes.Length);
    }

    private static string LoadEmbeddedOverlay()
    {
        var asm = Assembly.GetExecutingAssembly();
        var resourceName = asm.GetManifestResourceNames()
            .FirstOrDefault(n => n.EndsWith("overlay.html", StringComparison.OrdinalIgnoreCase));

        if (resourceName == null)
            return "<html><body><h1>overlay.html not found in resources</h1></body></html>";

        using var stream = asm.GetManifestResourceStream(resourceName)!;
        using var reader = new System.IO.StreamReader(stream, Encoding.UTF8);
        return reader.ReadToEnd();
    }

    public async ValueTask DisposeAsync()
    {
        _cts?.Cancel();
        try { _listener?.Stop(); } catch { }
        try { _listener?.Close(); } catch { }
        if (_serveLoop != null)
        {
            try { await _serveLoop.ConfigureAwait(false); } catch { }
        }
        _cts?.Dispose();
    }
}
