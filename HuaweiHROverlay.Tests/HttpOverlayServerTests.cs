using System.Net;
using System.Net.Sockets;
using System.Text.Json;
using HuaweiHROverlay.Core;
using Xunit;

namespace HuaweiHROverlay.Tests;

public sealed class HttpOverlayServerTests
{
    private static int GetFreeLoopbackPort()
    {
        using var listener = new TcpListener(IPAddress.Loopback, 0);
        listener.Start();
        int port = ((IPEndPoint)listener.LocalEndpoint).Port;
        listener.Stop();
        return port;
    }

    [Theory]
    [InlineData("A4C138F12345", true)]
    [InlineData("SIM", true)]
    [InlineData("550e8400-e29b-41d4-a716-446655440000", true)]
    [InlineData("watch_01", true)]
    [InlineData("", false)]
    [InlineData("   ", false)]
    [InlineData("../etc/passwd", false)]
    [InlineData("A4C1/evil", false)]
    [InlineData("<script>alert(1)</script>", false)]
    [InlineData("A4C1 2345", false)]
    public void TryValidateDeviceId_EnforcesStrictFormat(string raw, bool expected)
    {
        Assert.Equal(expected, LocalServerSecurity.TryValidateDeviceId(raw, out _));
    }

    [Theory]
    [InlineData("http://localhost:8764", 8764, false, true)]
    [InlineData("http://127.0.0.1:8764", 8764, false, true)]
    [InlineData("http://[::1]:8764", 8764, false, false)]
    [InlineData("https://evil.example", 8764, false, false)]
    [InlineData("http://localhost:9999", 8764, false, false)]
    [InlineData("http://localhost.evil.com:8764", 8764, false, false)]
    [InlineData("https://localhost:8764", 8764, false, false)]
    [InlineData(null, 8764, true, true)]
    [InlineData(null, 8764, false, false)]
    public void IsAllowedOrigin_ValidatesBoundLoopbackHostsAndPort(string? origin, int port, bool allowMissing, bool expected)
    {
        Assert.Equal(expected, LocalServerSecurity.IsAllowedOrigin(origin, port, allowMissing));
    }

    [Fact]
    public async Task HttpEndpoints_ServeOverlayAndStatus_WithoutWildcardCors()
    {
        int port = GetFreeLoopbackPort();
        await using var server = new HttpOverlayServer(port);
        server.Start();
        server.UpdateBpm("A4C138F12345", 98, true, "Huawei Band 9", sequence: 7);

        using var http = new HttpClient { BaseAddress = new Uri($"http://localhost:{port}") };

        // GET /
        using var rootRes = await http.GetAsync("/");
        Assert.Equal(HttpStatusCode.OK, rootRes.StatusCode);
        Assert.False(rootRes.Headers.Contains("Access-Control-Allow-Origin"));
        string html = await rootRes.Content.ReadAsStringAsync();
        Assert.Contains("<!DOCTYPE html>", html, StringComparison.OrdinalIgnoreCase);

        // GET /overlay/<validId>
        using var overlayRes = await http.GetAsync("/overlay/A4C138F12345?theme=neon");
        Assert.Equal(HttpStatusCode.OK, overlayRes.StatusCode);

        // GET /status with untrusted Origin -> NO Access-Control-Allow-Origin header
        using var evilReq = new HttpRequestMessage(HttpMethod.Get, "/status?device=A4C138F12345");
        evilReq.Headers.Add("Origin", "https://evil.example");
        using var evilRes = await http.SendAsync(evilReq);
        Assert.Equal(HttpStatusCode.OK, evilRes.StatusCode);
        Assert.False(evilRes.Headers.Contains("Access-Control-Allow-Origin"));

        // GET /status with IPv6 literal Origin ([::1]) -> NO Access-Control-Allow-Origin header (not bound)
        using var ipv6OriginReq = new HttpRequestMessage(HttpMethod.Get, "/status?device=A4C138F12345");
        ipv6OriginReq.Headers.Add("Origin", $"http://[::1]:{port}");
        using var ipv6OriginRes = await http.SendAsync(ipv6OriginReq);
        Assert.Equal(HttpStatusCode.OK, ipv6OriginRes.StatusCode);
        Assert.False(ipv6OriginRes.Headers.Contains("Access-Control-Allow-Origin"));

        // GET /status with trusted local Origin (localhost and 127.0.0.1) -> echoes exact origin (never *)
        using var localReq = new HttpRequestMessage(HttpMethod.Get, "/status?device=A4C138F12345");
        localReq.Headers.Add("Origin", $"http://localhost:{port}");
        using var localRes = await http.SendAsync(localReq);
        Assert.Equal(HttpStatusCode.OK, localRes.StatusCode);
        Assert.Equal($"http://localhost:{port}", localRes.Headers.GetValues("Access-Control-Allow-Origin").Single());

        using var ipv4Req = new HttpRequestMessage(HttpMethod.Get, "/status?device=A4C138F12345");
        ipv4Req.Headers.Add("Origin", $"http://127.0.0.1:{port}");
        using var ipv4Res = await http.SendAsync(ipv4Req);
        Assert.Equal(HttpStatusCode.OK, ipv4Res.StatusCode);
        Assert.Equal($"http://127.0.0.1:{port}", ipv4Res.Headers.GetValues("Access-Control-Allow-Origin").Single());

        using var doc = JsonDocument.Parse(await localRes.Content.ReadAsStringAsync());
        Assert.Equal(98, doc.RootElement.GetProperty("bpm").GetInt32());
        Assert.Equal(7, doc.RootElement.GetProperty("seq").GetInt64());
        Assert.Equal("live", doc.RootElement.GetProperty("state").GetString());
    }

    [Fact]
    public async Task HttpEndpoints_RejectInvalidDeviceIdsUnknownRoutesAndDisallowedMethods()
    {
        int port = GetFreeLoopbackPort();
        await using var server = new HttpOverlayServer(port);
        server.Start();

        using var http = new HttpClient { BaseAddress = new Uri($"http://127.0.0.1:{port}") };

        // Invalid device query on /status -> 400
        using var badStatus = await http.GetAsync("/status?device=..%2Fsecret");
        Assert.Equal(HttpStatusCode.BadRequest, badStatus.StatusCode);

        // Invalid device path on /overlay/ -> 400
        using var badOverlay = await http.GetAsync("/overlay/%3Cscript%3E");
        Assert.Equal(HttpStatusCode.BadRequest, badOverlay.StatusCode);

        // Unknown route -> 404
        using var notFound = await http.GetAsync("/admin/secret");
        Assert.Equal(HttpStatusCode.NotFound, notFound.StatusCode);

        // Non-GET method -> 405
        using var postRes = await http.PostAsync("/status", new StringContent("{}"));
        Assert.Equal(HttpStatusCode.MethodNotAllowed, postRes.StatusCode);

        // Disallowed OPTIONS origin -> 403
        using var optReq = new HttpRequestMessage(HttpMethod.Options, "/status");
        optReq.Headers.Add("Origin", "https://attacker.example");
        using var optRes = await http.SendAsync(optReq);
        Assert.Equal(HttpStatusCode.Forbidden, optRes.StatusCode);

        // IPv6 literal ([::1]) is not bound by HttpOverlayServer and must not return 200 OK.
        using var ipv6Client = new HttpClient { Timeout = TimeSpan.FromSeconds(2) };
        try
        {
            using var ipv6Res = await ipv6Client.GetAsync($"http://[::1]:{port}/status");
            Assert.NotEqual(HttpStatusCode.OK, ipv6Res.StatusCode);
        }
        catch (HttpRequestException)
        {
            // Expected: listener is not bound to IPv6 literal [::1].
        }
    }
}
