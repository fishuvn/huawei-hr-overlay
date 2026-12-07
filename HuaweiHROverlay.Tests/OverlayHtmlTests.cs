using System.Net;
using System.Net.Sockets;
using HuaweiHROverlay.Core;
using Xunit;

namespace HuaweiHROverlay.Tests;

public sealed class OverlayHtmlTests
{
    private static int GetFreeLoopbackPort()
    {
        using var listener = new TcpListener(IPAddress.Loopback, 0);
        listener.Start();
        int port = ((IPEndPoint)listener.LocalEndpoint).Port;
        listener.Stop();
        return port;
    }

    [Fact]
    public async Task EmbeddedOverlayHtml_SupportsAllThemesStatesAndVisibilityPauseWithoutForcedReflow()
    {
        int port = GetFreeLoopbackPort();
        await using var server = new HttpOverlayServer(port);
        server.Start();

        using var http = new HttpClient { BaseAddress = new Uri($"http://localhost:{port}") };
        string html = await http.GetStringAsync("/");

        // Themes and backward-compatible query parameters preserved
        Assert.Contains("theme-minimal", html);
        Assert.Contains("theme-neon", html);
        Assert.Contains("theme-pill", html);
        Assert.Contains("params.get('ecg')", html);
        Assert.Contains("params.get('zone')", html);
        Assert.Contains("params.get('stats')", html);
        Assert.Contains("params.get('autohide')", html);

        // Freshness & reconnecting states supported
        Assert.Contains("state-reconnecting", html);
        Assert.Contains("state-stale", html);
        Assert.Contains("RECONNECTING", html);
        Assert.Contains("STALE", html);

        // Visibility-aware rAF pausing present & forced reflow removed
        Assert.Contains("visibilitychange", html);
        Assert.Contains("cancelAnimationFrame", html);
        Assert.DoesNotContain("offsetWidth", html);

        // Illustrative waveform wording
        Assert.Contains("Illustrative heartbeat waveform", html);
    }
}
