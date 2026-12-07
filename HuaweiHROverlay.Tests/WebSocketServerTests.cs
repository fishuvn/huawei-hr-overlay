using System.Diagnostics;
using System.Net;
using System.Net.Sockets;
using System.Net.WebSockets;
using System.Text;
using HuaweiHROverlay.Core;
using Xunit;

namespace HuaweiHROverlay.Tests;

public sealed class WebSocketServerTests
{
    private static int GetFreeLoopbackPort()
    {
        using var listener = new TcpListener(IPAddress.Loopback, 0);
        listener.Start();
        int port = ((IPEndPoint)listener.LocalEndpoint).Port;
        listener.Stop();
        return port;
    }

    private static async Task<string> ReceiveTextAsync(ClientWebSocket ws, TimeSpan timeout)
    {
        using var cts = new CancellationTokenSource(timeout);
        var buf = new byte[4096];
        var sb = new StringBuilder();
        while (true)
        {
            var res = await ws.ReceiveAsync(buf.AsMemory(), cts.Token);
            if (res.MessageType == WebSocketMessageType.Close)
                return string.Empty;
            sb.Append(Encoding.UTF8.GetString(buf, 0, res.Count));
            if (res.EndOfMessage)
                return sb.ToString();
        }
    }

    [Fact]
    public async Task MultipleClients_DeviceFiltering_DeliversOnlySubscribedUpdates()
    {
        int port = GetFreeLoopbackPort();
        await using var server = new WebSocketServer(port);
        server.Start();

        using var allClient = new ClientWebSocket();
        using var dev1Client = new ClientWebSocket();
        using var dev2Client = new ClientWebSocket();

        await allClient.ConnectAsync(new Uri($"ws://localhost:{port}/"), CancellationToken.None);
        await dev1Client.ConnectAsync(new Uri($"ws://localhost:{port}/?device=DEV1"), CancellationToken.None);
        await dev2Client.ConnectAsync(new Uri($"ws://localhost:{port}/?device=DEV2"), CancellationToken.None);

        await WaitUntilAsync(() => server.ClientCount == 3, TimeSpan.FromSeconds(2));

        await server.BroadcastAsync("DEV1", "{\"bpm\":88,\"id\":\"DEV1\"}");
        await server.BroadcastAsync("DEV2", "{\"bpm\":144,\"id\":\"DEV2\"}");

        string all1 = await ReceiveTextAsync(allClient, TimeSpan.FromSeconds(2));
        string all2 = await ReceiveTextAsync(allClient, TimeSpan.FromSeconds(2));
        string d1 = await ReceiveTextAsync(dev1Client, TimeSpan.FromSeconds(2));
        string d2 = await ReceiveTextAsync(dev2Client, TimeSpan.FromSeconds(2));

        Assert.Contains("\"bpm\":88", all1);
        Assert.Contains("\"bpm\":144", all2);
        Assert.Contains("\"id\":\"DEV1\"", d1);
        Assert.Contains("\"id\":\"DEV2\"", d2);
    }

    [Fact]
    public async Task SlowOrNonReadingClient_DoesNotBlockBroadcastOrFastClient()
    {
        int port = GetFreeLoopbackPort();
        await using var server = new WebSocketServer(port, clientQueueCapacity: 4);
        server.Start();

        using var slowClient = new ClientWebSocket();
        using var fastClient = new ClientWebSocket();

        await slowClient.ConnectAsync(new Uri($"ws://localhost:{port}/"), CancellationToken.None);
        await fastClient.ConnectAsync(new Uri($"ws://localhost:{port}/"), CancellationToken.None);
        await WaitUntilAsync(() => server.ClientCount == 2, TimeSpan.FromSeconds(2));

        // Never read from slowClient; blast 40 frames and verify BroadcastAsync stays instant
        // and fastClient receives the newest frame promptly.
        var sw = Stopwatch.StartNew();
        for (int i = 1; i <= 40; i++)
        {
            await server.BroadcastAsync("DEV1", $"{{\"seq\":{i},\"bpm\":{60 + i}}}");
        }
        sw.Stop();

        Assert.True(sw.Elapsed < TimeSpan.FromSeconds(1), $"BroadcastAsync took {sw.Elapsed.TotalMilliseconds}ms");

        string lastReceived = string.Empty;
        for (int i = 0; i < 40; i++)
        {
            try
            {
                lastReceived = await ReceiveTextAsync(fastClient, TimeSpan.FromMilliseconds(400));
                if (lastReceived.Contains("\"seq\":40"))
                    break;
            }
            catch (OperationCanceledException)
            {
                break;
            }
        }

        Assert.Contains("\"seq\":40", lastReceived);
    }

    [Fact]
    public async Task ClientDisconnectAndServerShutdown_CleanUpClientCount()
    {
        int port = GetFreeLoopbackPort();
        var server = new WebSocketServer(port);
        server.Start();

        using var c1 = new ClientWebSocket();
        using var c2 = new ClientWebSocket();

        await c1.ConnectAsync(new Uri($"ws://127.0.0.1:{port}/"), CancellationToken.None);
        await c2.ConnectAsync(new Uri($"ws://localhost:{port}/"), CancellationToken.None);
        await WaitUntilAsync(() => server.ClientCount == 2, TimeSpan.FromSeconds(2));

        await c1.CloseAsync(WebSocketCloseStatus.NormalClosure, "bye", CancellationToken.None);
        await WaitUntilAsync(() => server.ClientCount == 1, TimeSpan.FromSeconds(2));
        Assert.Equal(1, server.ClientCount);

        await server.DisposeAsync();
        Assert.Equal(0, server.ClientCount);
    }

    [Fact]
    public async Task UntrustedOrigin_IsRejectedWith403_WhileLocalOverlayOriginIsAllowed()
    {
        int wsPort = GetFreeLoopbackPort();
        int httpPort = GetFreeLoopbackPort();
        await using var server = new WebSocketServer(wsPort, allowedHttpPort: httpPort);
        server.Start();

        // Untrusted browser origin must be rejected before upgrade.
        using (var evilWs = new ClientWebSocket())
        {
            evilWs.Options.SetRequestHeader("Origin", "https://evil.example");
            await Assert.ThrowsAsync<WebSocketException>(() =>
                evilWs.ConnectAsync(new Uri($"ws://localhost:{wsPort}/"), CancellationToken.None));
        }

        // Wrong local port origin must also be rejected.
        using (var wrongPortWs = new ClientWebSocket())
        {
            wrongPortWs.Options.SetRequestHeader("Origin", $"http://localhost:{httpPort + 1}");
            await Assert.ThrowsAsync<WebSocketException>(() =>
                wrongPortWs.ConnectAsync(new Uri($"ws://localhost:{wsPort}/"), CancellationToken.None));
        }

        // IPv6 literal origin ([::1]) must be rejected because listeners do not bind IPv6 literals.
        using (var ipv6OriginWs = new ClientWebSocket())
        {
            ipv6OriginWs.Options.SetRequestHeader("Origin", $"http://[::1]:{httpPort}");
            await Assert.ThrowsAsync<WebSocketException>(() =>
                ipv6OriginWs.ConnectAsync(new Uri($"ws://localhost:{wsPort}/"), CancellationToken.None));
        }

        // Invalid device query must be rejected.
        using (var badDeviceWs = new ClientWebSocket())
        {
            badDeviceWs.Options.SetRequestHeader("Origin", $"http://localhost:{httpPort}");
            await Assert.ThrowsAsync<WebSocketException>(() =>
                badDeviceWs.ConnectAsync(new Uri($"ws://localhost:{wsPort}/?device=bad%2Fid"), CancellationToken.None));
        }

        Assert.Equal(0, server.ClientCount);

        // Legitimate local overlay origins (localhost and 127.0.0.1) succeed.
        using (var validWs = new ClientWebSocket())
        {
            validWs.Options.SetRequestHeader("Origin", $"http://localhost:{httpPort}");
            await validWs.ConnectAsync(new Uri($"ws://localhost:{wsPort}/?device=BAND9"), CancellationToken.None);
            await WaitUntilAsync(() => server.ClientCount == 1, TimeSpan.FromSeconds(2));

            await server.BroadcastAsync("BAND9", "{\"bpm\":91}");
            string msg = await ReceiveTextAsync(validWs, TimeSpan.FromSeconds(2));
            Assert.Contains("\"bpm\":91", msg);
        }

        using (var ipv4OriginWs = new ClientWebSocket())
        {
            ipv4OriginWs.Options.SetRequestHeader("Origin", $"http://127.0.0.1:{httpPort}");
            await ipv4OriginWs.ConnectAsync(new Uri($"ws://127.0.0.1:{wsPort}/?device=BAND9"), CancellationToken.None);
            await WaitUntilAsync(() => server.ClientCount == 1, TimeSpan.FromSeconds(2));

            await server.BroadcastAsync("BAND9", "{\"bpm\":93}");
            string msg = await ReceiveTextAsync(ipv4OriginWs, TimeSpan.FromSeconds(2));
            Assert.Contains("\"bpm\":93", msg);
        }
    }

    private static async Task WaitUntilAsync(Func<bool> predicate, TimeSpan timeout)
    {
        var deadline = DateTime.UtcNow + timeout;
        while (!predicate())
        {
            if (DateTime.UtcNow > deadline)
                throw new TimeoutException("Condition was not met within timeout.");
            await Task.Delay(15);
        }
    }
}
