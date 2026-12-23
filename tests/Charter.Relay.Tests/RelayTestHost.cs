using System.Net;
using System.Net.Sockets;
using System.Security.Claims;
using System.Text.Encodings.Web;
using Charter.Relay;
using Microsoft.AspNetCore.Authentication;
using Microsoft.AspNetCore.Builder;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;

namespace Charter.Relay.Tests;

/// <summary>
/// The real relay application on a real loopback port, with GitHub sign-in replaced by a header: a request
/// carrying <c>X-Test-Login: name</c> is signed in as <c>name</c>. Everything after sign-in (the allow-list,
/// ownership, forwarding) is the production code. Shared with the browser tests.
/// </summary>
public sealed class RelayTestHost : IAsyncDisposable
{
    public const string LoginHeader = "X-Test-Login";

    private readonly WebApplication _app;

    private RelayTestHost(WebApplication app, Uri origin, string dataDir)
    {
        _app = app;
        Origin = origin;
        DataDir = dataDir;
    }

    /// <summary>The relay's public origin, ending in <c>/</c>.</summary>
    public Uri Origin { get; }

    public string DataDir { get; }

    /// <summary>The origin as an <c>Origin</c> header carries it (no trailing slash).</summary>
    public string OriginHeader => Origin.GetLeftPart(UriPartial.Authority);

    public static async Task<RelayTestHost> StartAsync(params string[] allowedLogins)
    {
        var port = FreePort();
        var origin = new Uri($"http://127.0.0.1:{port}/");
        var dataDir = Path.Combine(Path.GetTempPath(), "charter-relay-test-" + Guid.NewGuid().ToString("N"));
        var args = new List<string>
        {
            $"--urls={origin.GetLeftPart(UriPartial.Authority)}",
            $"--Relay:PublicOrigin={origin.GetLeftPart(UriPartial.Authority)}",
            $"--Relay:DataDir={dataDir}",
        };
        for (var i = 0; i < allowedLogins.Length; i++)
        {
            args.Add($"--Relay:AllowedLogins:{i}={allowedLogins[i]}");
        }

        var app = RelayHost.Build([.. args], builder =>
        {
            builder.Logging.ClearProviders();
            builder.Services.AddAuthentication()
                .AddScheme<AuthenticationSchemeOptions, HeaderLoginHandler>("Test", _ => { });
            builder.Services.PostConfigure<AuthenticationOptions>(auth =>
            {
                auth.DefaultAuthenticateScheme = "Test";
                auth.DefaultChallengeScheme = "Test";
            });
        });
        await app.StartAsync();
        return new RelayTestHost(app, origin, dataDir);
    }

    /// <summary>A client signed in as <paramref name="login"/> (or signed out when null). No redirects, no cookies.</summary>
    public HttpClient Client(string? login)
    {
        var client = new HttpClient(new SocketsHttpHandler { AllowAutoRedirect = false, UseCookies = false })
        {
            BaseAddress = Origin,
            Timeout = TimeSpan.FromSeconds(30),
        };
        if (login is not null)
        {
            client.DefaultRequestHeaders.Add(LoginHeader, login);
        }

        return client;
    }

    public async ValueTask DisposeAsync()
    {
        await _app.StopAsync();
        await _app.DisposeAsync();
        try
        {
            Directory.Delete(DataDir, recursive: true);
        }
        catch (IOException)
        {
        }
    }

    private static int FreePort()
    {
        using var listener = new TcpListener(IPAddress.Loopback, 0);
        listener.Start();
        return ((IPEndPoint)listener.LocalEndpoint).Port;
    }

    private sealed class HeaderLoginHandler(
        IOptionsMonitor<AuthenticationSchemeOptions> options, ILoggerFactory logger, UrlEncoder encoder)
        : AuthenticationHandler<AuthenticationSchemeOptions>(options, logger, encoder)
    {
        protected override Task<AuthenticateResult> HandleAuthenticateAsync()
        {
            var login = Request.Headers[LoginHeader].ToString();
            if (string.IsNullOrEmpty(login))
            {
                return Task.FromResult(AuthenticateResult.NoResult());
            }

            var identity = new ClaimsIdentity([new Claim(ClaimTypes.Name, login)], Scheme.Name);
            return Task.FromResult(AuthenticateResult.Success(new AuthenticationTicket(new ClaimsPrincipal(identity), Scheme.Name)));
        }
    }
}
