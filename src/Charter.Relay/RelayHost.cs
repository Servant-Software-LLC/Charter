using System.Diagnostics;
using System.Net.Http.Headers;
using System.Net.WebSockets;
using System.Security.Claims;
using System.Text.Json;
using Charter.Tunnel;
using Microsoft.AspNetCore.Authentication;
using Microsoft.AspNetCore.Authentication.Cookies;
using Microsoft.AspNetCore.Authentication.OAuth;
using Microsoft.AspNetCore.DataProtection;
using Microsoft.AspNetCore.Http.Features;
using Microsoft.Extensions.Options;

namespace Charter.Relay;

/// <summary>Builds the relay application (Charter #279).</summary>
/// <remarks>
/// <para>The relay does three things: it signs the owner in, it accepts the outbound tunnel a relayed
/// <c>charter review</c> opens, and it forwards a signed-in owner's browser requests down that tunnel.</para>
/// <para>It stores no plan text and logs no query strings, headers or bodies. The review's capability key
/// never reaches it: the authoring machine adds the key after a request leaves the tunnel.</para>
/// </remarks>
public static class RelayHost
{
    /// <summary>The OAuth scheme name for GitHub sign-in.</summary>
    public const string GitHubScheme = "GitHub";

    private static readonly TimeSpan HelloTimeout = TimeSpan.FromSeconds(10);
    private static readonly TimeSpan ResponseHeadTimeout = TimeSpan.FromSeconds(100);

    // The only request headers a browser's request carries down the tunnel. Cookies stay behind: the relay's
    // session cookie means nothing to the review server, and the machine adds its own.
    private static readonly string[] ForwardedRequestHeaders =
    [
        "Accept", "Accept-Language", "Content-Type", "If-None-Match", "If-Modified-Since", "Last-Event-ID", "Origin",
    ];

    // Response headers the relay never passes on. Set-Cookie would hand the browser the loopback server's
    // key cookie; the rest describe one hop, not the response.
    private static readonly HashSet<string> DroppedResponseHeaders = new(StringComparer.OrdinalIgnoreCase)
    {
        "Set-Cookie", "Connection", "Keep-Alive", "Transfer-Encoding", "Upgrade", "Date", "Server",
    };

    /// <summary>
    /// Build the application. <paramref name="configure"/> lets a test replace sign-in; production passes none.
    /// </summary>
    public static WebApplication Build(string[] args, Action<WebApplicationBuilder>? configure = null)
    {
        var builder = WebApplication.CreateBuilder(args);

        // The framework's own request log prints the full URL, query string included. The relay writes its
        // own line instead (method, path, status, time) and keeps the framework at Warning.
        builder.Logging.AddFilter("Microsoft.AspNetCore", LogLevel.Warning);

        builder.Services.Configure<RelayOptions>(builder.Configuration.GetSection(RelayOptions.Section));
        var options = builder.Configuration.GetSection(RelayOptions.Section).Get<RelayOptions>() ?? new RelayOptions();
        if (!Uri.TryCreate(options.PublicOrigin, UriKind.Absolute, out var publicOrigin)
            || publicOrigin.AbsolutePath != "/")
        {
            throw new InvalidOperationException(
                "Relay:PublicOrigin must be set to the origin browsers use, for example https://charter.example.com");
        }

        builder.Services.AddSingleton(TimeProvider.System);
        builder.Services.AddSingleton(services => new RelayStore(options.DataDir, services.GetRequiredService<TimeProvider>()));
        builder.Services.AddSingleton<DeviceFlow>();
        builder.Services.AddSingleton<TunnelHub>();

        // The session cookie is signed with these keys, so they must outlive a container restart.
        builder.Services.AddDataProtection()
            .SetApplicationName("charter-relay")
            .PersistKeysToFileSystem(new DirectoryInfo(Path.Combine(options.DataDir, "keys")));

        var authentication = builder.Services
            .AddAuthentication(auth =>
            {
                auth.DefaultScheme = CookieAuthenticationDefaults.AuthenticationScheme;
                auth.DefaultChallengeScheme = GitHubScheme;
            })
            .AddCookie(cookie =>
            {
                cookie.Cookie.Name = "charter-relay";
                cookie.Cookie.HttpOnly = true;
                cookie.Cookie.SameSite = SameSiteMode.Lax;
                cookie.Cookie.SecurePolicy = publicOrigin.Scheme == Uri.UriSchemeHttps
                    ? CookieSecurePolicy.Always
                    : CookieSecurePolicy.SameAsRequest;
                cookie.ExpireTimeSpan = TimeSpan.FromDays(30);
                cookie.SlidingExpiration = true;
            });

        if (configure is null)
        {
            if (string.IsNullOrEmpty(options.GitHubClientId) || string.IsNullOrEmpty(options.GitHubClientSecret))
            {
                throw new InvalidOperationException("Relay:GitHubClientId and Relay:GitHubClientSecret must be set.");
            }

            authentication.AddOAuth(GitHubScheme, github => ConfigureGitHub(github, options));
        }

        configure?.Invoke(builder);

        var app = builder.Build();

        // Behind the edge proxy the relay sees plain HTTP and an internal host name. Everything it builds
        // (OAuth redirect URIs, secure cookies) must use the public origin, so state it once, here.
        app.Use((context, next) =>
        {
            context.Request.Scheme = publicOrigin.Scheme;
            context.Request.Host = new HostString(publicOrigin.Authority);
            return next(context);
        });

        app.Use(async (context, next) =>
        {
            var started = Stopwatch.GetTimestamp();
            context.Response.Headers["X-Robots-Tag"] = "noindex";
            // Nothing leaves for another site. Not no-referrer: that makes a browser send "Origin: null" with the
            // relay's own forms, and IsOwnOrigin would refuse them.
            context.Response.Headers["Referrer-Policy"] = "same-origin";
            try
            {
                await next(context);
            }
            finally
            {
                // Path only: never the query string, headers or body.
                app.Logger.LogInformation("{Method} {Path} {Status} {Elapsed:0}ms",
                    context.Request.Method, context.Request.Path.Value, context.Response.StatusCode,
                    Stopwatch.GetElapsedTime(started).TotalMilliseconds);
            }
        });

        app.UseWebSockets(new WebSocketOptions { KeepAliveInterval = TimeSpan.FromSeconds(20) });
        app.UseAuthentication();

        MapPages(app, publicOrigin);
        MapDeviceApi(app, publicOrigin);
        MapTunnel(app, publicOrigin);
        MapReviews(app, publicOrigin);
        return app;
    }

    private static void ConfigureGitHub(OAuthOptions github, RelayOptions options)
    {
        github.ClientId = options.GitHubClientId;
        github.ClientSecret = options.GitHubClientSecret;
        github.CallbackPath = "/signin/callback";
        github.AuthorizationEndpoint = "https://github.com/login/oauth/authorize";
        github.TokenEndpoint = "https://github.com/login/oauth/access_token";
        github.UserInformationEndpoint = "https://api.github.com/user";
        github.SaveTokens = false;

        // No scope is requested: the relay needs only the public login, which the bare token already reads.
        github.Events.OnCreatingTicket = async context =>
        {
            using var request = new HttpRequestMessage(HttpMethod.Get, context.Options.UserInformationEndpoint);
            request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", context.AccessToken);
            request.Headers.UserAgent.ParseAdd("charter-relay");
            request.Headers.Accept.ParseAdd("application/vnd.github+json");
            using var response = await context.Backchannel.SendAsync(request, context.HttpContext.RequestAborted);
            response.EnsureSuccessStatusCode();
            using var user = JsonDocument.Parse(await response.Content.ReadAsStringAsync(context.HttpContext.RequestAborted));
            var login = user.RootElement.TryGetProperty("login", out var value) ? value.GetString() : null;

            var relay = context.HttpContext.RequestServices.GetRequiredService<IOptions<RelayOptions>>().Value;
            if (!relay.IsAllowed(login))
            {
                context.Fail("That GitHub account is not on this relay's allow-list.");
                return;
            }

            context.Identity!.AddClaim(new Claim(ClaimTypes.Name, login!));
        };
        github.Events.OnRemoteFailure = context =>
        {
            context.Response.Redirect("/denied");
            context.HandleResponse();
            return Task.CompletedTask;
        };
    }

    /// <summary>
    /// The signed-in owner's login, or null. The allow-list is checked on every request, so removing a login
    /// from the configuration locks that account out at once, whatever cookie it still holds.
    /// </summary>
    private static string? Owner(HttpContext context)
    {
        var login = context.User.Identity is { IsAuthenticated: true } ? context.User.Identity.Name : null;
        var relay = context.RequestServices.GetRequiredService<IOptions<RelayOptions>>().Value;
        return relay.IsAllowed(login) ? login : null;
    }

    // A state-changing request must come from the relay's own pages. SameSite=Lax already keeps the session
    // cookie off a cross-site POST; this refuses the request outright.
    private static bool IsOwnOrigin(HttpContext context, Uri publicOrigin) =>
        string.Equals(context.Request.Headers.Origin.ToString(), publicOrigin.GetLeftPart(UriPartial.Authority),
            StringComparison.OrdinalIgnoreCase);

    private static bool IsSafeReturnUrl(string? url) =>
        !string.IsNullOrEmpty(url) && url[0] == '/' && (url.Length == 1 || (url[1] != '/' && url[1] != '\\'));

    private static IResult Html(string page, int status = StatusCodes.Status200OK) =>
        Results.Content(page, "text/html; charset=utf-8", statusCode: status);

    private static IResult SignInFirst(HttpContext context)
    {
        var wantsPage = HttpMethods.IsGet(context.Request.Method)
            && context.Request.Headers.Accept.ToString().Contains("text/html", StringComparison.OrdinalIgnoreCase);
        if (!wantsPage)
        {
            return Results.StatusCode(StatusCodes.Status401Unauthorized);
        }

        var returnUrl = context.Request.Path.ToUriComponent() + context.Request.QueryString.ToUriComponent();
        return Results.Redirect("/signin?returnUrl=" + Uri.EscapeDataString(returnUrl));
    }

    private static void MapPages(WebApplication app, Uri publicOrigin)
    {
        app.MapGet("/healthz", () => Results.Text("ok"));

        app.MapGet("/", (HttpContext context, RelayStore store, TunnelHub hub) =>
        {
            var login = Owner(context);
            if (login is null)
            {
                return Html(context.User.Identity is { IsAuthenticated: true } ? Pages.Denied() : Pages.SignedOut());
            }

            var reviews = store.ReviewsFor(login).Select(r => (r, hub.Find(r.Id) is not null)).ToList();
            return Html(Pages.Home(login, reviews, store.MachinesFor(login)));
        });

        app.MapGet("/signin", (HttpContext context, string? returnUrl) =>
        {
            var target = IsSafeReturnUrl(returnUrl) ? returnUrl! : "/";
            return Owner(context) is not null
                ? Results.Redirect(target)
                : Results.Challenge(new AuthenticationProperties { RedirectUri = target });
        });

        app.MapGet("/signout", async (HttpContext context) =>
        {
            await context.SignOutAsync(CookieAuthenticationDefaults.AuthenticationScheme);
            return Results.Redirect("/");
        });

        app.MapGet("/denied", () => Html(Pages.Denied(), StatusCodes.Status403Forbidden));

        app.MapGet("/device", (HttpContext context, DeviceFlow devices, string? code) =>
        {
            var login = Owner(context);
            if (login is null)
            {
                return SignInFirst(context);
            }

            if (string.IsNullOrWhiteSpace(code))
            {
                return Html(Pages.DeviceForm(null));
            }

            var machine = devices.MachineFor(code);
            return machine is null
                ? Html(Pages.DeviceForm("That code is not waiting for approval. It may have expired; run charter relay login again."))
                : Html(Pages.DeviceConfirm(DeviceFlow.Normalize(code).Insert(4, "-"), machine, login));
        });

        app.MapPost("/device", async (HttpContext context, DeviceFlow devices, RelayStore store) =>
        {
            var login = Owner(context);
            if (login is null)
            {
                return Results.StatusCode(StatusCodes.Status401Unauthorized);
            }

            if (!IsOwnOrigin(context, publicOrigin))
            {
                return Results.StatusCode(StatusCodes.Status403Forbidden);
            }

            var form = await context.Request.ReadFormAsync(context.RequestAborted);
            return devices.Approve(form["code"], login, machine => store.CreateMachine(login, machine))
                ? Html(Pages.DeviceDone())
                : Html(Pages.DeviceForm("That code could not be approved. Run charter relay login again."));
        });
    }

    private static void MapDeviceApi(WebApplication app, Uri publicOrigin)
    {
        app.MapPost("/api/device/start", (DeviceStartRequest request, DeviceFlow devices) =>
        {
            var machine = (request.Machine ?? "").Trim();
            if (machine.Length is 0 or > 80 || machine.Any(char.IsControl))
            {
                return Results.BadRequest();
            }

            var started = devices.Start(machine);
            return started is null
                ? Results.StatusCode(StatusCodes.Status429TooManyRequests)
                : Results.Json(new DeviceStartResponse(
                    started.DeviceCode,
                    started.UserCode,
                    new Uri(publicOrigin, "/device?code=" + Uri.EscapeDataString(started.UserCode)).ToString(),
                    started.ExpiresInSeconds,
                    started.IntervalSeconds));
        });

        app.MapPost("/api/device/poll", (DevicePollRequest request, DeviceFlow devices) =>
        {
            var (state, token, login) = devices.Poll(request.DeviceCode);
            return state switch
            {
                DevicePollState.Approved => Results.Json(new DevicePollResponse(token!, login!)),
                DevicePollState.Pending => Results.StatusCode(StatusCodes.Status202Accepted),
                _ => Results.StatusCode(StatusCodes.Status410Gone),
            };
        });

        app.MapGet("/api/machine", (HttpContext context, RelayStore store, IOptions<RelayOptions> relay) =>
        {
            var machine = store.FindMachine(BearerToken(context));
            return machine is null || !relay.Value.IsAllowed(machine.Login)
                ? Results.StatusCode(StatusCodes.Status401Unauthorized)
                : Results.Json(new MachineStatusResponse(machine.Login, machine.Name));
        });

        app.MapDelete("/api/machine", (HttpContext context, RelayStore store) =>
        {
            var token = BearerToken(context);
            return token is not null && store.RevokeMachine(token)
                ? Results.NoContent()
                : Results.StatusCode(StatusCodes.Status401Unauthorized);
        });
    }

    private static string? BearerToken(HttpContext context)
    {
        var header = context.Request.Headers.Authorization.ToString();
        const string prefix = "Bearer ";
        return header.StartsWith(prefix, StringComparison.OrdinalIgnoreCase) ? header[prefix.Length..].Trim() : null;
    }

    private static void MapTunnel(WebApplication app, Uri publicOrigin)
    {
        app.Map(TunnelProtocol.TunnelPath, async (HttpContext context, RelayStore store, TunnelHub hub,
            IOptions<RelayOptions> relay) =>
        {
            if (!context.WebSockets.IsWebSocketRequest)
            {
                context.Response.StatusCode = StatusCodes.Status400BadRequest;
                return;
            }

            var machine = store.FindMachine(BearerToken(context));
            if (machine is null || !relay.Value.IsAllowed(machine.Login))
            {
                context.Response.StatusCode = StatusCodes.Status401Unauthorized;
                return;
            }

            using var socket = await context.WebSockets.AcceptWebSocketAsync();
            var ct = context.RequestAborted;

            TunnelMessage? hello;
            try
            {
                using var helloTimeout = CancellationTokenSource.CreateLinkedTokenSource(ct);
                helloTimeout.CancelAfter(HelloTimeout);
                var (type, frame) = await TunnelFrames.ReceiveAsync(socket, TunnelProtocol.MaxTextFrameBytes, helloTimeout.Token);
                hello = type == WebSocketMessageType.Text ? TunnelProtocol.Decode(frame.Span) : null;
            }
            catch (Exception ex) when (ex is OperationCanceledException or WebSocketException)
            {
                return;
            }

            var refusal = hello switch
            {
                null or { T: not TunnelProtocol.Hello } => "the first frame must be a hello",
                { Version: not TunnelProtocol.Version } =>
                    $"this relay speaks tunnel protocol {TunnelProtocol.Version}; update charter or the relay so they match",
                _ when !TunnelProtocol.IsValidReviewId(hello.ReviewId) => "the review id is not valid",
                _ when store.ClaimReview(hello.ReviewId!, machine.Login, PlanName(hello.Plan)) == ClaimResult.OwnedByAnother =>
                    "that review id belongs to another account",
                _ => null,
            };

            if (refusal is not null)
            {
                await SendAndCloseAsync(socket, new TunnelMessage { T = TunnelProtocol.Refused, Reason = refusal }, ct);
                return;
            }

            var reviewId = hello!.ReviewId!;
            var publicUrl = new Uri(publicOrigin, TunnelProtocol.ReviewPathPrefix + reviewId + "/").ToString();
            await socket.SendAsync(
                TunnelProtocol.Encode(new TunnelMessage { T = TunnelProtocol.Ready, PublicUrl = publicUrl }),
                WebSocketMessageType.Text, endOfMessage: true, ct);

            var connection = new TunnelConnection(socket, reviewId, machine.Login, PlanName(hello.Plan));
            hub.Register(connection);
            try
            {
                await connection.RunAsync(ct);
            }
            finally
            {
                hub.Unregister(connection);
            }
        });
    }

    private static string PlanName(string? plan)
    {
        var name = new string((plan ?? "").Where(c => !char.IsControl(c)).ToArray()).Trim();
        return name.Length == 0 ? "plan" : name[..Math.Min(name.Length, 120)];
    }

    private static async Task SendAndCloseAsync(WebSocket socket, TunnelMessage message, CancellationToken ct)
    {
        try
        {
            await socket.SendAsync(TunnelProtocol.Encode(message), WebSocketMessageType.Text, endOfMessage: true, ct);
            await socket.CloseAsync(WebSocketCloseStatus.PolicyViolation, "refused", ct);
        }
        catch (Exception ex) when (ex is WebSocketException or OperationCanceledException)
        {
            // The machine already went away.
        }
    }

    private static void MapReviews(WebApplication app, Uri publicOrigin)
    {
        app.Map("/r/{id}/{**rest}", (HttpContext context, string id, RelayStore store, TunnelHub hub) =>
            ForwardAsync(context, id, store, hub, publicOrigin));
    }

    private static async Task<IResult> ForwardAsync(
        HttpContext context, string id, RelayStore store, TunnelHub hub, Uri publicOrigin)
    {
        // /r/<id> with no trailing slash would make the page's relative links resolve one level too high.
        // Routing treats the two spellings as one route, so the distinction is made here, and before any
        // lookup: the redirect says nothing about whether the id exists.
        if (context.Request.Path.Value is { } requested && !requested.AsSpan(TunnelProtocol.ReviewPathPrefix.Length).Contains('/'))
        {
            return Results.Redirect(context.Request.Path.ToUriComponent() + "/" + context.Request.QueryString.ToUriComponent());
        }

        var login = Owner(context);
        if (login is null)
        {
            // Before sign-in a known id and an unknown id answer identically, so an id cannot be probed.
            return SignInFirst(context);
        }

        // An id that does not exist and an id that belongs to someone else are the same answer too.
        var review = TunnelProtocol.IsValidReviewId(id) ? store.FindReview(id) : null;
        if (review is null || !RelayStore.SameLogin(review.Login, login))
        {
            return Html(Pages.NotFound(), StatusCodes.Status404NotFound);
        }

        var request = context.Request;
        var safe = HttpMethods.IsGet(request.Method) || HttpMethods.IsHead(request.Method);
        if (!safe && !IsOwnOrigin(context, publicOrigin))
        {
            return Results.StatusCode(StatusCodes.Status403Forbidden);
        }

        var tunnel = hub.Find(id);
        if (tunnel is null)
        {
            return Html(Pages.Offline(review.Plan), StatusCodes.Status503ServiceUnavailable);
        }

        var body = await ReadBodyAsync(request, context.RequestAborted);
        if (body is null)
        {
            return Results.StatusCode(StatusCodes.Status413PayloadTooLarge);
        }

        var prefix = TunnelProtocol.ReviewPathPrefix.Length + id.Length;
        var path = new PathString(request.Path.Value![prefix..]).ToUriComponent() + request.QueryString.ToUriComponent();
        var headers = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        foreach (var name in ForwardedRequestHeaders)
        {
            if (request.Headers.TryGetValue(name, out var value) && value.Count > 0)
            {
                headers[name] = value.ToString();
            }
        }

        PendingResponse? pending;
        try
        {
            pending = await tunnel.SendRequestAsync(request.Method, path, headers, body, context.RequestAborted);
        }
        catch (Exception ex) when (ex is WebSocketException or ObjectDisposedException)
        {
            return Html(Pages.Offline(review.Plan), StatusCodes.Status503ServiceUnavailable);
        }

        if (pending is null)
        {
            return Results.StatusCode(StatusCodes.Status503ServiceUnavailable);
        }

        try
        {
            TunnelMessage head;
            try
            {
                head = await pending.Head.Task.WaitAsync(ResponseHeadTimeout, context.RequestAborted);
            }
            catch (TunnelException)
            {
                return Html(Pages.Offline(review.Plan), StatusCodes.Status503ServiceUnavailable);
            }
            catch (TimeoutException)
            {
                return Results.StatusCode(StatusCodes.Status504GatewayTimeout);
            }

            return new StreamedResponse(head, pending, tunnel);
        }
        catch (OperationCanceledException)
        {
            await tunnel.CancelAsync(pending.Id);
            throw;
        }
        finally
        {
            // A response that reached StreamedResponse releases its stream when the body ends; every other
            // exit releases it here.
            if (!pending.Head.Task.IsCompletedSuccessfully)
            {
                await tunnel.CancelAsync(pending.Id);
            }
        }
    }

    // Null when the body is larger than the relay forwards.
    private static async Task<byte[]?> ReadBodyAsync(HttpRequest request, CancellationToken ct)
    {
        if (request.ContentLength is > TunnelProtocol.MaxRequestBodyBytes)
        {
            return null;
        }

        using var buffer = new MemoryStream();
        var chunk = new byte[16 * 1024];
        int read;
        while ((read = await request.Body.ReadAsync(chunk, ct)) > 0)
        {
            if (buffer.Length + read > TunnelProtocol.MaxRequestBodyBytes)
            {
                return null;
            }

            buffer.Write(chunk, 0, read);
        }

        return buffer.ToArray();
    }

    /// <summary>Writes a tunnelled response to the browser as its chunks arrive.</summary>
    private sealed class StreamedResponse(TunnelMessage head, PendingResponse pending, TunnelConnection tunnel) : IResult
    {
        public async Task ExecuteAsync(HttpContext context)
        {
            var response = context.Response;
            var finished = false;
            try
            {
                response.StatusCode = head.Status ?? StatusCodes.Status502BadGateway;
                foreach (var (name, value) in head.Headers ?? [])
                {
                    if (!DroppedResponseHeaders.Contains(name))
                    {
                        response.Headers[name] = value;
                    }
                }

                // A live stream (the page's /events) must reach the browser event by event.
                context.Features.Get<IHttpResponseBodyFeature>()?.DisableBuffering();
                await response.StartAsync(context.RequestAborted);
                await foreach (var chunk in pending.Body.Reader.ReadAllAsync(context.RequestAborted))
                {
                    await response.Body.WriteAsync(chunk, context.RequestAborted);
                    await response.Body.FlushAsync(context.RequestAborted);
                }

                finished = true;
            }
            catch (TunnelException)
            {
                // The machine went offline mid-response. The headers are sent; cutting the connection is the
                // only honest signal left, and the page's own "server lost" banner reports it.
                context.Abort();
            }
            finally
            {
                // Release the stream on the tunnel that carried it, never on one that has replaced it since.
                if (finished)
                {
                    tunnel.Complete(pending.Id);
                }
                else
                {
                    await tunnel.CancelAsync(pending.Id);
                }
            }
        }
    }

    private sealed record DeviceStartRequest(string? Machine);

    private sealed record DeviceStartResponse(
        string DeviceCode, string UserCode, string VerifyUrl, int ExpiresIn, int Interval);

    private sealed record DevicePollRequest(string? DeviceCode);

    private sealed record DevicePollResponse(string Token, string Login);

    private sealed record MachineStatusResponse(string Login, string Machine);
}
