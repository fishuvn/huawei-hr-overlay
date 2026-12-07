namespace HuaweiHROverlay.Core;

public sealed record ObsOverlayOptions(
    string? DeviceId = null,
    string Theme = "glass",
    bool ShowWaveform = true,
    bool ShowZone = true,
    bool ShowStats = false,
    bool ShowName = false,
    bool AutoHideOffline = false,
    int HttpPort = HttpOverlayServer.Port);

/// <summary>
/// Builds OBS Browser Source URLs while preserving query parameter compatibility (?ecg=, ?theme=, etc.).
/// </summary>
public static class ObsOverlayUrlBuilder
{
    public static string Build(ObsOverlayOptions options)
    {
        string basePath = string.IsNullOrWhiteSpace(options.DeviceId)
            ? $"http://localhost:{options.HttpPort}/"
            : $"http://localhost:{options.HttpPort}/overlay/{Uri.EscapeDataString(options.DeviceId.Trim())}";

        var query = new List<string>();

        string theme = (options.Theme ?? "glass").Trim().ToLowerInvariant();
        if (theme is "minimal" or "neon" or "pill")
            query.Add($"theme={theme}");

        // Keep ?ecg=0 parameter name for backward compatibility with existing OBS browser sources.
        if (!options.ShowWaveform) query.Add("ecg=0");
        if (!options.ShowZone) query.Add("zone=0");
        if (options.ShowStats) query.Add("stats=1");
        if (options.ShowName) query.Add("name=1");
        if (options.AutoHideOffline) query.Add("autohide=1");

        return query.Count == 0 ? basePath : $"{basePath}?{string.Join("&", query)}";
    }
}
