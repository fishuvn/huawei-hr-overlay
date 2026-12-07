using System.Collections.Concurrent;
using System.Net;
using System.Net.WebSockets;
using System.Text;
using System.Text.RegularExpressions;
using System.Threading.Channels;

namespace HuaweiHROverlay.Core;

/// <summary>
/// High-throughput, isolated local WebSocket broadcast server.
/// Each connected client owns a bounded outbound queue (DropOldest) and dedicated sender worker
/// so a slow or stalled client never blocks BroadcastAsync or delays healthy OBS overlays.
///
/// Clients connect to ws://localhost:8765/?device=&lt;DEVICE_ID&gt; to receive only that
/// device's updates; clients without a device parameter receive all devices.
/// </summary>
public class WebSocketServer : IAsyncDisposable
{
    public const int Port = 8765;
    public const int DefaultClientQueueCapacity = 8;
    private static readonly TimeSpan DefaultSendTimeout = TimeSpan.FromSeconds(5);

    private readonly HttpListener _listener = new();
    private readonly ConcurrentDictionary<long, ClientSession> _clients = new();
    private readonly int _clientQueueCapacity;
    private readonly TimeSpan _sendTimeout;
    private CancellationTokenSource? _cts;
    private Task? _acceptLoop;
    private long _nextClientId;
    private int _disposed;

    public int ListeningPort { get; }
    public string Uri => $"ws://localhost:{ListeningPort}/";
    public int ClientCount => _clients.Count;

    public event EventHandler<int>? ClientCountChanged;

    public WebSocketServer(
        int port = Port,
        int clientQueueCapacity = DefaultClientQueueCapacity,
        TimeSpan? sendTimeout = null)
    {
        if (port is <= 0 or > 65535)
            throw new ArgumentOutOfRangeException(nameof(port));
        if (clientQueueCapacity < 1)
            throw new ArgumentOutOfRangeException(nameof(clientQueueCapacity));

        ListeningPort = port;
        _clientQueueCapacity = clientQueueCapacity;
        _sendTimeout = sendTimeout ?? DefaultSendTimeout;
    }

    public void Start()
    {
        if (Volatile.Read(ref _disposed) != 0)
            throw new ObjectDisposedException(nameof(WebSocketServer));

        _cts = new CancellationTokenSource();
        _listener.Prefixes.Add($"http://localhost:{ListeningPort}/");
        _listener.Prefixes.Add($"http://127.0.0.1:{ListeningPort}/");
        _listener.Start();
        _acceptLoop = AcceptLoopAsync(_cts.Token);
    }

    /// <summary>
    /// Enqueues a JSON payload to all matching clients without awaiting network I/O.
    /// Bounded per-client channels drop stale frames if a client falls behind.
    /// </summary>
    public Task BroadcastAsync(string deviceId, string json)
    {
        if (Volatile.Read(ref _disposed) != 0 || _clients.IsEmpty)
            return Task.CompletedTask;

        ReadOnlyMemory<byte> payload = Encoding.UTF8.GetBytes(json);

        foreach (var kv in _clients)
        {
            var session = kv.Value;
            if (!session.MatchesDevice(deviceId))
                continue;

            if (session.Socket.State != WebSocketState.Open || !session.TryEnqueue(payload))
            {
                session.Cancel();
            }
        }

        return Task.CompletedTask;
    }

    private async Task AcceptLoopAsync(CancellationToken ct)
    {
        while (!ct.IsCancellationRequested)
        {
            HttpListenerContext ctx;
            try { ctx = await _listener.GetContextAsync().ConfigureAwait(false); }
            catch { break; }

            if (ctx.Request.IsWebSocketRequest)
            {
                _ = HandleClientAsync(ctx, ct);
            }
            else
            {
                ctx.Response.StatusCode = 400;
                ctx.Response.Close();
            }
        }
    }

    private async Task HandleClientAsync(HttpListenerContext ctx, CancellationToken serverCt)
    {
        WebSocketContext wsCtx;
        try { wsCtx = await ctx.AcceptWebSocketAsync(null).ConfigureAwait(false); }
        catch { return; }

        string? deviceId = ParseDeviceFilter(ctx.Request.Url?.Query);
        long clientId = Interlocked.Increment(ref _nextClientId);
        var session = new ClientSession(
            clientId,
            wsCtx.WebSocket,
            deviceId,
            _clientQueueCapacity,
            _sendTimeout,
            serverCt);

        _clients[clientId] = session;
        RaiseClientCountChanged();

        session.StartSender();

        try
        {
            var buf = new byte[256];
            while (session.Socket.State == WebSocketState.Open && !session.Token.IsCancellationRequested)
            {
                var result = await session.Socket.ReceiveAsync(buf.AsMemory(), session.Token).ConfigureAwait(false);
                if (result.MessageType == WebSocketMessageType.Close)
                {
                    if (session.Socket.State is WebSocketState.Open or WebSocketState.CloseReceived)
                    {
                        using var closeCts = new CancellationTokenSource(TimeSpan.FromSeconds(1));
                        try
                        {
                            await session.Socket.CloseOutputAsync(
                                WebSocketCloseStatus.NormalClosure,
                                string.Empty,
                                closeCts.Token).ConfigureAwait(false);
                        }
                        catch { }
                    }
                    break;
                }
            }
        }
        catch { /* client disconnected, timed out, or server shutting down */ }
        finally
        {
            RemoveClient(clientId);
            await session.DisposeAsync().ConfigureAwait(false);
        }
    }

    private void RemoveClient(long clientId)
    {
        if (_clients.TryRemove(clientId, out _))
            RaiseClientCountChanged();
    }

    private void RaiseClientCountChanged()
    {
        if (Volatile.Read(ref _disposed) == 0)
            ClientCountChanged?.Invoke(this, _clients.Count);
    }

    private static string? ParseDeviceFilter(string? query)
    {
        if (string.IsNullOrEmpty(query)) return null;
        var m = Regex.Match(query, @"(?:^|[?&])device=([^&]+)", RegexOptions.IgnoreCase);
        if (!m.Success) return null;
        string decoded = System.Uri.UnescapeDataString(m.Groups[1].Value).Trim();
        return string.IsNullOrEmpty(decoded) ? null : decoded.ToUpperInvariant();
    }

    public async ValueTask DisposeAsync()
    {
        if (Interlocked.Exchange(ref _disposed, 1) != 0)
            return;

        _cts?.Cancel();
        // Stop first: a pending GetContextAsync only unblocks when the listener stops.
        try { _listener.Stop(); } catch { }

        if (_acceptLoop != null)
        {
            try { await _acceptLoop.WaitAsync(TimeSpan.FromSeconds(3)).ConfigureAwait(false); } catch { }
        }

        var snapshot = _clients.ToArray();
        _clients.Clear();

        var cleanupTasks = snapshot.Select(kv => kv.Value.DisposeAsync().AsTask()).ToArray();
        if (cleanupTasks.Length > 0)
        {
            try { await Task.WhenAll(cleanupTasks).WaitAsync(TimeSpan.FromSeconds(3)).ConfigureAwait(false); } catch { }
        }

        _cts?.Dispose();
    }

    private sealed class ClientSession : IAsyncDisposable
    {
        private readonly Channel<ReadOnlyMemory<byte>> _channel;
        private readonly CancellationTokenSource _cts;
        private readonly TimeSpan _sendTimeout;
        private Task? _senderTask;
        private int _disposed;

        public long Id { get; }
        public WebSocket Socket { get; }
        public string? SubscribedDeviceId { get; }
        public CancellationToken Token => _cts.Token;

        public ClientSession(
            long id,
            WebSocket socket,
            string? subscribedDeviceId,
            int queueCapacity,
            TimeSpan sendTimeout,
            CancellationToken serverCt)
        {
            Id = id;
            Socket = socket;
            SubscribedDeviceId = subscribedDeviceId;
            _sendTimeout = sendTimeout;
            _cts = CancellationTokenSource.CreateLinkedTokenSource(serverCt);
            _channel = Channel.CreateBounded<ReadOnlyMemory<byte>>(new BoundedChannelOptions(queueCapacity)
            {
                FullMode = BoundedChannelFullMode.DropOldest,
                SingleReader = true,
                SingleWriter = false
            });
        }

        public bool MatchesDevice(string deviceId) =>
            SubscribedDeviceId == null
            || string.Equals(SubscribedDeviceId, deviceId, StringComparison.OrdinalIgnoreCase);

        public bool TryEnqueue(ReadOnlyMemory<byte> payload)
        {
            if (Volatile.Read(ref _disposed) != 0) return false;
            return _channel.Writer.TryWrite(payload);
        }

        public void StartSender()
        {
            _senderTask = Task.Run(SenderLoopAsync);
        }

        public void Cancel()
        {
            try { _cts.Cancel(); } catch (ObjectDisposedException) { }
        }

        private async Task SenderLoopAsync()
        {
            try
            {
                await foreach (var payload in _channel.Reader.ReadAllAsync(_cts.Token).ConfigureAwait(false))
                {
                    if (Socket.State != WebSocketState.Open)
                        break;

                    using var sendCts = CancellationTokenSource.CreateLinkedTokenSource(_cts.Token);
                    sendCts.CancelAfter(_sendTimeout);

                    await Socket.SendAsync(payload, WebSocketMessageType.Text, endOfMessage: true, sendCts.Token)
                        .ConfigureAwait(false);
                }
            }
            catch
            {
                // Faulted, timed-out, or cancelled send terminates this client session only.
                Cancel();
            }
        }

        public async ValueTask DisposeAsync()
        {
            if (Interlocked.Exchange(ref _disposed, 1) != 0)
                return;

            _channel.Writer.TryComplete();
            Cancel();

            if (_senderTask != null)
            {
                try { await _senderTask.WaitAsync(TimeSpan.FromSeconds(2)).ConfigureAwait(false); } catch { }
            }

            try
            {
                if (Socket.State == WebSocketState.Open)
                {
                    using var closeCts = new CancellationTokenSource(TimeSpan.FromMilliseconds(500));
                    await Socket.CloseAsync(WebSocketCloseStatus.NormalClosure, "Server shutting down", closeCts.Token)
                        .ConfigureAwait(false);
                }
            }
            catch
            {
                try { Socket.Abort(); } catch { }
            }

            try { Socket.Dispose(); } catch { }
            _cts.Dispose();
        }
    }
}
