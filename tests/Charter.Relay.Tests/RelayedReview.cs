using System.Net;
using Charter.Server;

namespace Charter.Relay.Tests;

/// <summary>
/// One plan under a real loopback <see cref="ReviewServer"/>, relayed through a <see cref="RelayTestHost"/>
/// by a real <see cref="RelayTunnel"/>, for a machine attached as <c>login</c>.
/// </summary>
public sealed class RelayedReview : IAsyncDisposable
{
    private readonly string _directory;
    private RelayTunnel? _tunnel;

    private RelayedReview(string directory, ReviewSession session, ReviewServer server, RelayTunnelOptions options)
    {
        _directory = directory;
        Session = session;
        Server = server;
        Options = options;
    }

    public ReviewSession Session { get; }

    public ReviewServer Server { get; }

    public RelayTunnelOptions Options { get; }

    public string PlanPath => Session.SourcePath;

    /// <summary>The path of the relayed review on the relay, ending in <c>/</c>.</summary>
    public string PublicPath => $"/r/{Options.ReviewId}/";

    public string Key => Session.Key.Value;

    public static async Task<RelayedReview> StartAsync(
        RelayTestHost relay, string login, string markdown = "# Relayed Plan\n\nA paragraph to review.\n",
        string? reviewId = null)
    {
        var directory = Path.Combine(Path.GetTempPath(), "charter-relayed-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(directory);
        var planPath = Path.Combine(directory, "plan.charter.md");
        await File.WriteAllTextAsync(planPath, markdown);

        var session = ReviewSession.Create(planPath);
        var server = ReviewServer.Start(session, new ReviewServerOptions { BindAddress = IPAddress.Loopback, Port = 0 });
        var options = new RelayTunnelOptions
        {
            RelayUrl = relay.Origin,
            Token = await AttachMachineAsync(relay, login),
            ReviewId = reviewId ?? Guid.NewGuid().ToString("N"),
            PlanName = "plan.charter.md",
            LocalAddress = server.Address,
            Key = session.Key.Value,
        };

        var review = new RelayedReview(directory, session, server, options);
        await review.ConnectAsync();
        return review;
    }

    /// <summary>
    /// Attach a machine for <paramref name="login"/> the way a person does: start the code flow, approve the
    /// code as the signed-in owner, and collect the token.
    /// </summary>
    public static async Task<string> AttachMachineAsync(RelayTestHost relay, string login)
    {
        using var anonymous = relay.Client(null);
        var accounts = new RelayAccountClient(anonymous, relay.Origin);
        var prompt = await accounts.StartLoginAsync("test-machine", CancellationToken.None);

        using var owner = relay.Client(login);
        using var approve = new HttpRequestMessage(HttpMethod.Post, "/device")
        {
            Content = new FormUrlEncodedContent(new Dictionary<string, string> { ["code"] = prompt.UserCode }),
        };
        approve.Headers.Add("Origin", relay.OriginHeader);
        using var approved = await owner.SendAsync(approve);
        approved.EnsureSuccessStatusCode();

        var account = await accounts.PollLoginAsync(prompt.DeviceCode, CancellationToken.None);
        return account?.Token ?? throw new InvalidOperationException("the code was not approved");
    }

    /// <summary>Open (or reopen) the tunnel and return the public URL the relay reports.</summary>
    public async Task<string> ConnectAsync()
    {
        _tunnel = new RelayTunnel(Options);
        return await _tunnel.StartAsync().WaitAsync(TimeSpan.FromSeconds(15));
    }

    /// <summary>Close the tunnel, as a sleeping or stopped authoring machine would.</summary>
    public async Task DisconnectAsync()
    {
        if (_tunnel is not null)
        {
            await _tunnel.DisposeAsync();
            _tunnel = null;
        }
    }

    public async ValueTask DisposeAsync()
    {
        await DisconnectAsync();
        Server.Dispose();
        try
        {
            Directory.Delete(_directory, recursive: true);
        }
        catch (IOException)
        {
        }
    }
}
