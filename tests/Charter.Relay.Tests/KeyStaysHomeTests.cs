using System.Net;
using System.Net.Sockets;
using System.Net.WebSockets;
using System.Text;
using Charter.Server;
using Charter.Tunnel;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.Logging;
using Xunit;

namespace Charter.Relay.Tests;

/// <summary>
/// The capability key never leaves the authoring machine (Charter #279). These tests stand in for the relay
/// with a recorder that keeps EVERY frame the tunnel client sends, so "the relay never receives the key" is
/// checked against the bytes themselves, not against what a well-behaved relay would pass on.
/// </summary>
public sealed class KeyStaysHomeTests
{
    private const string PublicOrigin = "https://relay.example";

    [Fact]
    public async Task No_frame_sent_up_the_tunnel_contains_the_capability_key()
    {
        await using var recorder = await RecordingRelay.StartAsync();
        await using var review = await LocalReview.StartAsync(recorder, "# Plan\n\nSee [the sibling](other.md).\n");
        await File.WriteAllTextAsync(Path.Combine(review.Directory, "other.md"), "# Sibling\n");

        // What a relayed browser does: load the page, follow a link, read the queue, post an answer.
        // The keyed page load is the one response on which the loopback server sets its key cookie.
        await recorder.RequestAsync("GET", "/");
        await recorder.RequestAsync("GET", "/?key=relay");
        await recorder.RequestAsync("GET", "/other.md");
        await recorder.RequestAsync("GET", "/api/annotations?key=relay");
        await recorder.RequestAsync("GET", "/api/sessions?key=relay");
        var posted = await recorder.RequestAsync("POST", "/api/relay/answers",
            """{"questionId":"q1","mode":"single","values":["A"],"target":"human"}""", origin: PublicOrigin);

        Assert.Equal(200, posted.Status);
        Assert.NotEmpty(recorder.Frames);
        Assert.All(recorder.Frames, frame => Assert.DoesNotContain(review.Key, frame));
    }

    [Fact]
    public async Task The_page_served_through_the_tunnel_sets_no_cookie()
    {
        await using var recorder = await RecordingRelay.StartAsync();
        await using var review = await LocalReview.StartAsync(recorder, "# Plan\n");

        var page = await recorder.RequestAsync("GET", "/?key=relay");

        Assert.Equal(200, page.Status);
        Assert.DoesNotContain(page.Headers.Keys, name => string.Equals(name, "Set-Cookie", StringComparison.OrdinalIgnoreCase));
    }

    [Fact]
    public async Task A_post_from_a_foreign_origin_is_refused_by_the_review_server_itself()
    {
        await using var recorder = await RecordingRelay.StartAsync();
        await using var review = await LocalReview.StartAsync(recorder, "# Plan\n");

        // Even if a relay forwarded it, the tunnel hands a foreign Origin to the server unchanged.
        var response = await recorder.RequestAsync("POST", "/api/relay/answers",
            """{"questionId":"q1","mode":"single","values":["A"],"target":"human"}""", origin: "https://evil.example");

        Assert.Equal(403, response.Status);
    }

    [Fact]
    public async Task A_request_that_guesses_at_a_key_is_refused_not_repaired()
    {
        await using var recorder = await RecordingRelay.StartAsync();
        await using var review = await LocalReview.StartAsync(recorder, "# Plan\n");

        // Only the exact placeholder is swapped. Anything else reaches the server as written and fails its gate.
        var wrong = await recorder.RequestAsync("GET", "/api/annotations?key=guess");

        Assert.Equal(401, wrong.Status);
    }

    private sealed record Recorded(int Status, Dictionary<string, string> Headers, string Body);

    /// <summary>A loopback review server with a real tunnel client pointed at the recorder.</summary>
    private sealed class LocalReview : IAsyncDisposable
    {
        private readonly ReviewServer _server;
        private readonly RelayTunnel _tunnel;

        private LocalReview(string directory, ReviewSession session, ReviewServer server, RelayTunnel tunnel)
        {
            Directory = directory;
            Key = session.Key.Value;
            _server = server;
            _tunnel = tunnel;
        }

        public string Directory { get; }

        public string Key { get; }

        public static async Task<LocalReview> StartAsync(RecordingRelay recorder, string markdown)
        {
            var directory = Path.Combine(Path.GetTempPath(), "charter-keyhome-" + Guid.NewGuid().ToString("N"));
            System.IO.Directory.CreateDirectory(directory);
            var planPath = Path.Combine(directory, "plan.charter.md");
            await File.WriteAllTextAsync(planPath, markdown);

            var session = ReviewSession.Create(planPath);
            var server = ReviewServer.Start(session, new ReviewServerOptions { BindAddress = IPAddress.Loopback, Port = 0 });
            var tunnel = new RelayTunnel(new RelayTunnelOptions
            {
                RelayUrl = recorder.Address,
                Token = "recorder-token",
                ReviewId = Guid.NewGuid().ToString("N"),
                PlanName = "plan.charter.md",
                LocalAddress = server.Address,
                Key = session.Key.Value,
            });
            await tunnel.StartAsync().WaitAsync(TimeSpan.FromSeconds(15));
            return new LocalReview(directory, session, server, tunnel);
        }

        public async ValueTask DisposeAsync()
        {
            await _tunnel.DisposeAsync();
            _server.Dispose();
            try
            {
                System.IO.Directory.Delete(Directory, recursive: true);
            }
            catch (IOException)
            {
            }
        }
    }

    /// <summary>Accepts one tunnel, sends it requests, and keeps every frame it sends back.</summary>
    private sealed class RecordingRelay : IAsyncDisposable
    {
        private readonly WebApplication _app;
        private readonly TaskCompletionSource<WebSocket> _socket = new(TaskCreationOptions.RunContinuationsAsynchronously);
        private readonly TaskCompletionSource _closed = new(TaskCreationOptions.RunContinuationsAsynchronously);
        private long _nextId;

        private RecordingRelay(WebApplication app, Uri address)
        {
            _app = app;
            Address = address;
        }

        public Uri Address { get; }

        /// <summary>Every frame received, text as-is and binary decoded as Latin-1 so a key in a body is found.</summary>
        public List<string> Frames { get; } = [];

        public static async Task<RecordingRelay> StartAsync()
        {
            using var probe = new TcpListener(IPAddress.Loopback, 0);
            probe.Start();
            var address = new Uri($"http://127.0.0.1:{((IPEndPoint)probe.LocalEndpoint).Port}/");
            probe.Stop();

            var builder = WebApplication.CreateBuilder();
            builder.Logging.ClearProviders();
            builder.WebHost.UseUrls(address.GetLeftPart(UriPartial.Authority));
            var app = builder.Build();
            var recorder = new RecordingRelay(app, address);
            app.UseWebSockets();
            app.Map(TunnelProtocol.TunnelPath, async (HttpContext context) =>
            {
                using var socket = await context.WebSockets.AcceptWebSocketAsync();
                var (_, hello) = await TunnelFrames.ReceiveAsync(socket, TunnelProtocol.MaxTextFrameBytes, context.RequestAborted);
                lock (recorder.Frames)
                {
                    recorder.Frames.Add(Encoding.UTF8.GetString(hello.Span));
                }

                var reviewId = TunnelProtocol.Decode(hello.Span)!.ReviewId;
                await socket.SendAsync(
                    TunnelProtocol.Encode(new TunnelMessage { T = TunnelProtocol.Ready, PublicUrl = $"{PublicOrigin}/r/{reviewId}/" }),
                    WebSocketMessageType.Text, true, context.RequestAborted);
                recorder._socket.SetResult(socket);
                await recorder._closed.Task;
            });
            await app.StartAsync();
            return recorder;
        }

        public async Task<Recorded> RequestAsync(string method, string path, string? body = null, string? origin = null)
        {
            var socket = await _socket.Task.WaitAsync(TimeSpan.FromSeconds(15));
            using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(15));
            var id = ++_nextId;
            var headers = new Dictionary<string, string> { ["Accept"] = "*/*" };
            if (origin is not null)
            {
                headers["Origin"] = origin;
            }

            if (body is not null)
            {
                headers["Content-Type"] = "application/json";
            }

            await socket.SendAsync(
                TunnelProtocol.Encode(new TunnelMessage
                {
                    T = TunnelProtocol.Request,
                    Id = id,
                    Method = method,
                    Path = path,
                    Headers = headers,
                    Body = body is null ? null : Convert.ToBase64String(Encoding.UTF8.GetBytes(body)),
                }),
                WebSocketMessageType.Text, true, timeout.Token);

            TunnelMessage? head = null;
            var content = new MemoryStream();
            while (true)
            {
                var (type, frame) = await TunnelFrames.ReceiveAsync(socket, TunnelProtocol.MaxTextFrameBytes, timeout.Token);
                lock (Frames)
                {
                    Frames.Add(type == WebSocketMessageType.Text
                        ? Encoding.UTF8.GetString(frame.Span)
                        : Encoding.Latin1.GetString(frame.Span));
                }

                if (type == WebSocketMessageType.Binary)
                {
                    Assert.True(TunnelProtocol.TryDecodeChunk(frame, out _, out var chunk));
                    content.Write(chunk.Span);
                    continue;
                }

                var message = TunnelProtocol.Decode(frame.Span)!;
                if (message.T == TunnelProtocol.ResponseHead)
                {
                    head = message;
                }
                else if (message.T == TunnelProtocol.End)
                {
                    return new Recorded(head!.Status!.Value, head.Headers ?? [], Encoding.UTF8.GetString(content.ToArray()));
                }
                else if (message.T == TunnelProtocol.Abort)
                {
                    throw new InvalidOperationException("aborted: " + message.Reason);
                }
            }
        }

        public async ValueTask DisposeAsync()
        {
            _closed.TrySetResult();
            await _app.StopAsync();
            await _app.DisposeAsync();
        }
    }
}
