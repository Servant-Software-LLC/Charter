using System.Collections.Concurrent;
using System.Net.WebSockets;
using System.Threading.Channels;
using Charter.Tunnel;

namespace Charter.Relay;

/// <summary>One response travelling up a tunnel: its head, then its body chunks.</summary>
internal sealed class PendingResponse(long id)
{
    public long Id { get; } = id;

    /// <summary>Completes with the <see cref="TunnelProtocol.ResponseHead"/> frame, or faults.</summary>
    public TaskCompletionSource<TunnelMessage> Head { get; } =
        new(TaskCreationOptions.RunContinuationsAsynchronously);

    /// <summary>Body chunks in order. Completed on <see cref="TunnelProtocol.End"/>, faulted on abort.</summary>
    public Channel<ReadOnlyMemory<byte>> Body { get; } = Channel.CreateBounded<ReadOnlyMemory<byte>>(
        new BoundedChannelOptions(TunnelConnection.MaxBufferedChunks) { SingleReader = true, SingleWriter = true });

    public void Fail(Exception error)
    {
        Head.TrySetException(error);
        Body.Writer.TryComplete(error);
    }
}

/// <summary>The tunnel was lost, or the machine could not replay the request.</summary>
internal sealed class TunnelException(string message) : Exception(message);

/// <summary>One authoring machine's live tunnel for one review.</summary>
internal sealed class TunnelConnection(WebSocket socket, string reviewId, string login, string plan)
{
    /// <summary>How many requests may be in flight on one tunnel (a page holds one long-lived stream).</summary>
    internal const int MaxStreams = 32;

    /// <summary>How many body chunks are buffered for one slow browser before the tunnel waits.</summary>
    internal const int MaxBufferedChunks = 256;

    private readonly ConcurrentDictionary<long, PendingResponse> _streams = new();
    private readonly SemaphoreSlim _send = new(1, 1);
    private long _nextId;

    public string ReviewId { get; } = reviewId;

    public string Login { get; } = login;

    public string Plan { get; } = plan;

    /// <summary>
    /// Send one request down the tunnel. Returns null when the tunnel already carries
    /// <see cref="MaxStreams"/> requests.
    /// </summary>
    public async Task<PendingResponse?> SendRequestAsync(
        string method, string path, Dictionary<string, string> headers, byte[]? body, CancellationToken ct)
    {
        if (_streams.Count >= MaxStreams)
        {
            return null;
        }

        var pending = new PendingResponse(Interlocked.Increment(ref _nextId));
        _streams[pending.Id] = pending;
        try
        {
            await SendAsync(new TunnelMessage
            {
                T = TunnelProtocol.Request,
                Id = pending.Id,
                Method = method,
                Path = path,
                Headers = headers,
                Body = body is { Length: > 0 } ? Convert.ToBase64String(body) : null,
            }, ct);
        }
        catch
        {
            _streams.TryRemove(pending.Id, out _);
            throw;
        }

        return pending;
    }

    /// <summary>The browser went away: forget the stream and tell the machine to stop replaying it.</summary>
    public async Task CancelAsync(long id)
    {
        if (!_streams.TryRemove(id, out _))
        {
            return;
        }

        try
        {
            using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(5));
            await SendAsync(new TunnelMessage { T = TunnelProtocol.Cancel, Id = id }, timeout.Token);
        }
        catch (Exception ex) when (ex is WebSocketException or OperationCanceledException or ObjectDisposedException)
        {
            // The tunnel is going away; the receive loop fails every remaining stream.
        }
    }

    /// <summary>Release a finished stream.</summary>
    public void Complete(long id) => _streams.TryRemove(id, out _);

    /// <summary>Read frames until the tunnel closes, then fail whatever was still in flight.</summary>
    public async Task RunAsync(CancellationToken ct)
    {
        try
        {
            while (socket.State == WebSocketState.Open)
            {
                var (type, frame) = await TunnelFrames.ReceiveAsync(socket, TunnelProtocol.MaxTextFrameBytes, ct);
                if (type == WebSocketMessageType.Close)
                {
                    break;
                }

                if (type == WebSocketMessageType.Binary)
                {
                    if (TunnelProtocol.TryDecodeChunk(frame, out var id, out var body)
                        && _streams.TryGetValue(id, out var stream))
                    {
                        // Awaiting here is the back-pressure: a browser that reads slowly slows its machine.
                        await stream.Body.Writer.WriteAsync(body, ct);
                    }

                    continue;
                }

                var message = TunnelProtocol.Decode(frame.Span);
                if (message is null || !_streams.TryGetValue(message.Id, out var pending))
                {
                    continue;
                }

                switch (message.T)
                {
                    case TunnelProtocol.ResponseHead:
                        pending.Head.TrySetResult(message);
                        break;
                    case TunnelProtocol.End:
                        pending.Body.Writer.TryComplete();
                        break;
                    case TunnelProtocol.Abort:
                        pending.Fail(new TunnelException(message.Reason ?? "the authoring machine could not answer"));
                        break;
                }
            }
        }
        catch (Exception ex) when (ex is WebSocketException or OperationCanceledException or ChannelClosedException)
        {
            // Fall through: every in-flight stream is failed below.
        }
        finally
        {
            foreach (var stream in _streams.Values)
            {
                stream.Fail(new TunnelException("the authoring session went offline"));
            }

            _streams.Clear();
        }
    }

    /// <summary>Close the socket, best-effort. Used when a newer tunnel replaces this one.</summary>
    public void Abort() => socket.Abort();

    private async Task SendAsync(TunnelMessage message, CancellationToken ct)
    {
        var frame = TunnelProtocol.Encode(message);
        await _send.WaitAsync(ct);
        try
        {
            await socket.SendAsync(frame, WebSocketMessageType.Text, endOfMessage: true, ct);
        }
        finally
        {
            _send.Release();
        }
    }
}

/// <summary>The live tunnels, by review id.</summary>
internal sealed class TunnelHub
{
    private readonly ConcurrentDictionary<string, TunnelConnection> _tunnels = new(StringComparer.Ordinal);

    /// <summary>
    /// Make <paramref name="connection"/> the tunnel for its review. A reconnect can arrive before the dead
    /// socket it replaces has been noticed, so an existing tunnel for the same review is dropped.
    /// </summary>
    public void Register(TunnelConnection connection)
    {
        TunnelConnection? replaced = null;
        _tunnels.AddOrUpdate(connection.ReviewId, connection, (_, existing) =>
        {
            replaced = existing;
            return connection;
        });
        replaced?.Abort();
    }

    /// <summary>Remove <paramref name="connection"/>, unless a newer tunnel has already replaced it.</summary>
    public void Unregister(TunnelConnection connection) =>
        _tunnels.TryRemove(new KeyValuePair<string, TunnelConnection>(connection.ReviewId, connection));

    /// <summary>The live tunnel for <paramref name="reviewId"/>, or null when its machine is offline.</summary>
    public TunnelConnection? Find(string reviewId) => _tunnels.GetValueOrDefault(reviewId);
}
