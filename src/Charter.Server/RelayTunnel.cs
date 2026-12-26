using System.Collections.Concurrent;
using System.Net;
using System.Net.Http.Headers;
using System.Net.WebSockets;
using Charter.Tunnel;

namespace Charter.Server;

/// <summary>What a <see cref="RelayTunnel"/> needs to serve one review through a relay.</summary>
public sealed record RelayTunnelOptions
{
    /// <summary>The relay's base URL, as given to <c>charter relay login</c>.</summary>
    public required Uri RelayUrl { get; init; }

    /// <summary>This machine's relay token.</summary>
    public required string Token { get; init; }

    /// <summary>The stable public id of the review.</summary>
    public required string ReviewId { get; init; }

    /// <summary>The plan's file name, shown on the relay's list page. Never its path or its text.</summary>
    public required string PlanName { get; init; }

    /// <summary>The loopback review server's address.</summary>
    public required Uri LocalAddress { get; init; }

    /// <summary>The review's capability key. It is used on loopback only and is never sent to the relay.</summary>
    public required string Key { get; init; }
}

/// <summary>The relay refused this machine or this review; retrying would not help.</summary>
public sealed class RelayRefusedException(string message) : Exception(message);

/// <summary>
/// The authoring machine's end of a relayed review (Charter #279): one OUTBOUND WebSocket to the relay, over
/// which the relay sends browser requests to be replayed against the loopback review server.
/// </summary>
/// <remarks>
/// <para>Nothing here listens. The review server stays bound to loopback; this class is an HTTP client of
/// it, and a WebSocket client of the relay.</para>
/// <para><b>The capability key stays on this machine.</b> The relayed page sends
/// <see cref="TunnelProtocol.KeyPlaceholder"/> where the loopback page sends the key, and the real key is
/// substituted here, after the request has left the tunnel. Response <c>Set-Cookie</c> headers, which would
/// carry the key cookie, are never sent up.</para>
/// <para>The routes only an agent uses (drain, peek, acknowledge) are not reachable through the tunnel: a
/// browser has no business draining the queue the local <c>charter poll</c> owns.</para>
/// </remarks>
public sealed class RelayTunnel : IAsyncDisposable
{
    private static readonly TimeSpan MaxBackoff = TimeSpan.FromSeconds(30);

    private static readonly string[] ReplayedRequestHeaders =
        ["Accept", "Accept-Language", "If-None-Match", "If-Modified-Since", "Last-Event-ID"];

    private static readonly HashSet<string> WithheldResponseHeaders = new(StringComparer.OrdinalIgnoreCase)
    {
        "Set-Cookie", "Connection", "Keep-Alive", "Transfer-Encoding", "Upgrade",
    };

    private readonly RelayTunnelOptions _options;
    private readonly HttpClient _local;
    private readonly CancellationTokenSource _stop = new();
    private readonly ConcurrentDictionary<long, CancellationTokenSource> _inFlight = new();
    private readonly TaskCompletionSource<string> _firstReady = new(TaskCreationOptions.RunContinuationsAsynchronously);
    private readonly Action<string> _log;
    private Task? _loop;
    private string? _publicOrigin;

    /// <summary>Create a tunnel. <paramref name="log"/> receives one-line status changes (lost, restored).</summary>
    public RelayTunnel(RelayTunnelOptions options, Action<string>? log = null)
    {
        ArgumentNullException.ThrowIfNull(options);
        if (!TunnelProtocol.IsValidReviewId(options.ReviewId))
        {
            throw new ArgumentException("The review id is not valid.", nameof(options));
        }

        _options = options;
        _log = log ?? (_ => { });
        _local = new HttpClient(new SocketsHttpHandler
        {
            UseCookies = false,
            AllowAutoRedirect = false,
            UseProxy = false,
        })
        {
            // The page's /events response lives as long as the page does.
            Timeout = Timeout.InfiniteTimeSpan,
        };
    }

    /// <summary>
    /// Connect and keep the tunnel up until disposed. The returned task completes with the review's public
    /// URL once the relay has registered it, or faults with <see cref="RelayRefusedException"/> when the
    /// relay refuses, or with the connection error when the FIRST attempt cannot reach the relay at all.
    /// </summary>
    public Task<string> StartAsync()
    {
        _loop ??= Task.Run(RunAsync);
        return _firstReady.Task;
    }

    /// <inheritdoc />
    public async ValueTask DisposeAsync()
    {
        await _stop.CancelAsync();
        if (_loop is not null)
        {
            try
            {
                await _loop;
            }
            catch (OperationCanceledException)
            {
                // Stopping is the point.
            }
        }

        _local.Dispose();
        _stop.Dispose();
    }

    /// <summary>The WebSocket endpoint for a relay base URL: same host, <c>ws</c>/<c>wss</c>, the tunnel path.</summary>
    internal static Uri TunnelEndpoint(Uri relayUrl) => new UriBuilder(relayUrl)
    {
        Scheme = relayUrl.Scheme == Uri.UriSchemeHttps ? "wss" : "ws",
        Path = TunnelProtocol.TunnelPath,
        Query = "",
    }.Uri;

    private async Task RunAsync()
    {
        var ct = _stop.Token;
        var backoff = TimeSpan.FromSeconds(1);
        var everConnected = false;
        while (!ct.IsCancellationRequested)
        {
            try
            {
                using var socket = new ClientWebSocket();
                socket.Options.SetRequestHeader("Authorization", "Bearer " + _options.Token);
                socket.Options.KeepAliveInterval = TimeSpan.FromSeconds(20);
                socket.Options.CollectHttpResponseDetails = true;
                try
                {
                    await socket.ConnectAsync(TunnelEndpoint(_options.RelayUrl), ct);
                }
                catch (WebSocketException) when (socket.HttpStatusCode == HttpStatusCode.Unauthorized)
                {
                    throw new RelayRefusedException(
                        "the relay no longer accepts this machine's token; run `charter relay login` again");
                }

                await HandshakeAsync(socket, ct);

                if (everConnected)
                {
                    _log("the relay connection is back.");
                }

                everConnected = true;
                backoff = TimeSpan.FromSeconds(1);
                await ServeAsync(socket, ct);
            }
            catch (OperationCanceledException) when (ct.IsCancellationRequested)
            {
                break;
            }
            catch (RelayRefusedException ex)
            {
                // Refusal is final: a bad token or a foreign review id does not heal by retrying.
                if (!_firstReady.TrySetException(ex))
                {
                    _log($"the relay refused the review ({ex.Message}); it is no longer reachable there.");
                }

                return;
            }
            catch (Exception ex) when (ex is WebSocketException or HttpRequestException or IOException or OperationCanceledException)
            {
                if (!everConnected)
                {
                    // Nothing was ever promised: report the failure to the caller, who decides what to do.
                    _firstReady.TrySetException(ex);
                    return;
                }
            }
            finally
            {
                CancelInFlight();
            }

            if (ct.IsCancellationRequested)
            {
                break;
            }

            _log($"the relay connection was lost; retrying in {backoff.TotalSeconds:0}s. The loopback review is unaffected.");
            try
            {
                await Task.Delay(backoff, ct);
            }
            catch (OperationCanceledException)
            {
                break;
            }

            backoff = TimeSpan.FromTicks(Math.Min(backoff.Ticks * 2, MaxBackoff.Ticks));
        }
    }

    private async Task HandshakeAsync(ClientWebSocket socket, CancellationToken ct)
    {
        await socket.SendAsync(
            TunnelProtocol.Encode(new TunnelMessage
            {
                T = TunnelProtocol.Hello,
                Version = TunnelProtocol.Version,
                ReviewId = _options.ReviewId,
                Plan = _options.PlanName,
            }),
            WebSocketMessageType.Text, endOfMessage: true, ct);

        var (type, frame) = await TunnelFrames.ReceiveAsync(socket, TunnelProtocol.MaxTextFrameBytes, ct);
        var reply = type == WebSocketMessageType.Text ? TunnelProtocol.Decode(frame.Span) : null;
        if (reply is { T: TunnelProtocol.Refused })
        {
            throw new RelayRefusedException(reply.Reason ?? "no reason given");
        }

        if (reply is not { T: TunnelProtocol.Ready, PublicUrl: not null }
            || !Uri.TryCreate(reply.PublicUrl, UriKind.Absolute, out var publicUrl))
        {
            throw new WebSocketException("the relay did not acknowledge the review");
        }

        _publicOrigin = publicUrl.GetLeftPart(UriPartial.Authority);
        _firstReady.TrySetResult(reply.PublicUrl);
    }

    private async Task ServeAsync(ClientWebSocket socket, CancellationToken ct)
    {
        using var sendLock = new SemaphoreSlim(1, 1);
        var replays = new ConcurrentDictionary<long, Task>();
        try
        {
            while (socket.State == WebSocketState.Open)
            {
                var (type, frame) = await TunnelFrames.ReceiveAsync(socket, TunnelProtocol.MaxTextFrameBytes, ct);
                if (type == WebSocketMessageType.Close)
                {
                    return;
                }

                var message = type == WebSocketMessageType.Text ? TunnelProtocol.Decode(frame.Span) : null;
                switch (message?.T)
                {
                    case TunnelProtocol.Request:
                        var cancel = CancellationTokenSource.CreateLinkedTokenSource(ct);
                        _inFlight[message.Id] = cancel;
                        var id = message.Id;
                        replays[id] = Task.Run(async () =>
                        {
                            try
                            {
                                await ReplayAsync(socket, sendLock, message, cancel.Token);
                            }
                            finally
                            {
                                _inFlight.TryRemove(id, out _);
                                cancel.Dispose();
                                replays.TryRemove(id, out _);
                            }
                        }, CancellationToken.None);
                        break;

                    case TunnelProtocol.Cancel:
                        if (_inFlight.TryGetValue(message.Id, out var running))
                        {
                            try
                            {
                                await running.CancelAsync();
                            }
                            catch (ObjectDisposedException)
                            {
                                // It finished between the lookup and the cancel.
                            }
                        }

                        break;
                }
            }
        }
        finally
        {
            // The send lock is disposed when this method returns, so no replay may outlive it.
            CancelInFlight();
            await Task.WhenAll(replays.Values);
        }
    }

    private void CancelInFlight()
    {
        foreach (var running in _inFlight.Values)
        {
            try
            {
                running.Cancel();
            }
            catch (ObjectDisposedException)
            {
                // Already finished.
            }
        }
    }

    private async Task ReplayAsync(ClientWebSocket socket, SemaphoreSlim sendLock, TunnelMessage request, CancellationToken ct)
    {
        try
        {
            var path = request.Path ?? "/";
            if (!IsBrowserRoute(request.Method ?? "GET", path))
            {
                await SendTextAsync(socket, sendLock,
                    new TunnelMessage { T = TunnelProtocol.ResponseHead, Id = request.Id, Status = (int)HttpStatusCode.NotFound }, ct);
                await SendTextAsync(socket, sendLock, new TunnelMessage { T = TunnelProtocol.End, Id = request.Id }, ct);
                return;
            }

            using var local = BuildLocalRequest(request, path);
            using var response = await _local.SendAsync(local, HttpCompletionOption.ResponseHeadersRead, ct);

            var headers = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
            foreach (var header in response.Headers.Concat(response.Content.Headers))
            {
                if (!WithheldResponseHeaders.Contains(header.Key))
                {
                    headers[header.Key] = string.Join(", ", header.Value);
                }
            }

            await SendTextAsync(socket, sendLock, new TunnelMessage
            {
                T = TunnelProtocol.ResponseHead,
                Id = request.Id,
                Status = (int)response.StatusCode,
                Headers = headers,
            }, ct);

            await using var body = await response.Content.ReadAsStreamAsync(ct);
            var buffer = new byte[TunnelProtocol.MaxChunkBytes];
            int read;
            while ((read = await body.ReadAsync(buffer, ct)) > 0)
            {
                var chunk = TunnelProtocol.EncodeChunk(request.Id, buffer.AsSpan(0, read));
                await sendLock.WaitAsync(ct);
                try
                {
                    await socket.SendAsync(chunk, WebSocketMessageType.Binary, endOfMessage: true, ct);
                }
                finally
                {
                    sendLock.Release();
                }
            }

            await SendTextAsync(socket, sendLock, new TunnelMessage { T = TunnelProtocol.End, Id = request.Id }, ct);
        }
        catch (OperationCanceledException)
        {
            // The browser went away, or the tunnel is closing. Nothing more to say on this stream.
        }
        catch (Exception ex) when (ex is HttpRequestException or IOException or WebSocketException or ObjectDisposedException)
        {
            try
            {
                using var brief = new CancellationTokenSource(TimeSpan.FromSeconds(5));
                await SendTextAsync(socket, sendLock,
                    new TunnelMessage { T = TunnelProtocol.Abort, Id = request.Id, Reason = "the review server did not answer" },
                    brief.Token);
            }
            catch (Exception inner) when (inner is WebSocketException or OperationCanceledException or ObjectDisposedException)
            {
                // The tunnel itself is gone; the relay fails the stream on its side.
            }
        }
    }

    private static async Task SendTextAsync(ClientWebSocket socket, SemaphoreSlim sendLock, TunnelMessage message, CancellationToken ct)
    {
        var frame = TunnelProtocol.Encode(message);
        await sendLock.WaitAsync(ct);
        try
        {
            await socket.SendAsync(frame, WebSocketMessageType.Text, endOfMessage: true, ct);
        }
        finally
        {
            sendLock.Release();
        }
    }

    private HttpRequestMessage BuildLocalRequest(TunnelMessage request, string path)
    {
        var target = new Uri(_options.LocalAddress, SubstituteKey(path, _options.Key));
        var local = new HttpRequestMessage(new HttpMethod(request.Method ?? "GET"), target);
        var headers = request.Headers ?? [];

        foreach (var name in ReplayedRequestHeaders)
        {
            if (headers.TryGetValue(name, out var value))
            {
                local.Headers.TryAddWithoutValidation(name, value);
            }
        }

        // A followed link carries no key, so the loopback server accepts its key cookie on a page GET. The
        // relayed browser never holds that cookie; it is presented here instead.
        local.Headers.TryAddWithoutValidation(
            "Cookie", $"{ReviewServer.KeyCookieName(_options.LocalAddress.Port)}={_options.Key}");

        // The server's CSRF gate compares Origin with its own loopback address. A request from the relay's
        // own pages is translated to that address; any other origin is passed through unchanged, so the
        // server refuses it exactly as it would refuse it on loopback.
        if (headers.TryGetValue("Origin", out var origin))
        {
            local.Headers.TryAddWithoutValidation("Origin",
                string.Equals(origin, _publicOrigin, StringComparison.OrdinalIgnoreCase)
                    ? _options.LocalAddress.GetLeftPart(UriPartial.Authority)
                    : origin);
        }

        if (request.Body is not null)
        {
            local.Content = new ByteArrayContent(Convert.FromBase64String(request.Body));
            if (headers.TryGetValue("Content-Type", out var contentType)
                && MediaTypeHeaderValue.TryParse(contentType, out var parsed))
            {
                local.Content.Headers.ContentType = parsed;
            }
        }

        return local;
    }

    /// <summary>
    /// Swap <see cref="TunnelProtocol.KeyPlaceholder"/> for the real key in the two places the page sends
    /// one: the <c>/api/&lt;key&gt;/...</c> path segment and the <c>key=</c> query parameter.
    /// </summary>
    internal static string SubstituteKey(string pathAndQuery, string key)
    {
        var queryStart = pathAndQuery.IndexOf('?', StringComparison.Ordinal);
        var path = queryStart < 0 ? pathAndQuery : pathAndQuery[..queryStart];
        var query = queryStart < 0 ? "" : pathAndQuery[(queryStart + 1)..];

        const string keyedPrefix = "/api/" + TunnelProtocol.KeyPlaceholder + "/";
        if (path.StartsWith(keyedPrefix, StringComparison.Ordinal))
        {
            path = "/api/" + key + "/" + path[keyedPrefix.Length..];
        }

        if (query.Length == 0)
        {
            return path;
        }

        var parts = query.Split('&');
        for (var i = 0; i < parts.Length; i++)
        {
            if (parts[i] == "key=" + TunnelProtocol.KeyPlaceholder)
            {
                parts[i] = "key=" + key;
            }
        }

        return path + "?" + string.Join('&', parts);
    }

    /// <summary>
    /// False for the routes only the local agent uses: draining (<c>/api/poll</c>), peeking answers
    /// (<c>GET /api/answers</c>) and every acknowledgement (<c>.../ack</c>). Those empty or advance the queue
    /// that <c>charter poll</c> owns, and no review page calls them.
    /// </summary>
    internal static bool IsBrowserRoute(string method, string pathAndQuery)
    {
        var queryStart = pathAndQuery.IndexOf('?', StringComparison.Ordinal);
        var path = (queryStart < 0 ? pathAndQuery : pathAndQuery[..queryStart]).TrimEnd('/');
        if (!path.StartsWith("/api/", StringComparison.Ordinal))
        {
            return true;
        }

        if (path.EndsWith("/ack", StringComparison.Ordinal) || path == "/api/poll")
        {
            return false;
        }

        return !(path == "/api/answers" && string.Equals(method, "GET", StringComparison.OrdinalIgnoreCase));
    }
}
