using System.Net;
using Charter.Server;
using Microsoft.Extensions.Time.Testing;
using Xunit;

namespace Charter.Relay.Tests;

/// <summary>Attaching a machine by an approved code, and the relay's small durable state (Charter #279).</summary>
public sealed class RelayAccountTests
{
    [Fact]
    public async Task A_machine_is_attached_by_approving_its_code_and_the_token_then_works()
    {
        await using var relay = await RelayTestHost.StartAsync("alice");
        using var anonymous = relay.Client(null);
        var accounts = new RelayAccountClient(anonymous, relay.Origin);

        var prompt = await accounts.StartLoginAsync("studio", CancellationToken.None);
        Assert.StartsWith(relay.Origin + "device?code=", prompt.VerifyUrl);
        Assert.Null(await accounts.PollLoginAsync(prompt.DeviceCode, CancellationToken.None));

        using var alice = relay.Client("alice");
        var confirm = await alice.GetStringAsync("/device?code=" + prompt.UserCode);
        Assert.Contains("studio", confirm);

        using var approve = Approve(relay, prompt.UserCode);
        using var approved = await alice.SendAsync(approve);
        Assert.Equal(HttpStatusCode.OK, approved.StatusCode);

        var account = await accounts.PollLoginAsync(prompt.DeviceCode, CancellationToken.None);
        Assert.NotNull(account);
        Assert.Equal("alice", account.Login);

        var status = await accounts.StatusAsync(account.Token, CancellationToken.None);
        Assert.Equal("studio", status?.Machine);

        // The token is handed over once: a second poll with the same code finds nothing.
        await Assert.ThrowsAsync<TimeoutException>(() => accounts.PollLoginAsync(prompt.DeviceCode, CancellationToken.None));

        Assert.True(await accounts.RevokeAsync(account.Token, CancellationToken.None));
        Assert.Null(await accounts.StatusAsync(account.Token, CancellationToken.None));
    }

    [Fact]
    public async Task A_code_cannot_be_approved_signed_out_or_from_another_origin()
    {
        await using var relay = await RelayTestHost.StartAsync("alice");
        using var anonymous = relay.Client(null);
        var accounts = new RelayAccountClient(anonymous, relay.Origin);
        var prompt = await accounts.StartLoginAsync("studio", CancellationToken.None);

        using var signedOut = await anonymous.SendAsync(Approve(relay, prompt.UserCode));
        Assert.Equal(HttpStatusCode.Unauthorized, signedOut.StatusCode);

        using var alice = relay.Client("alice");
        var crossSite = Approve(relay, prompt.UserCode);
        crossSite.Headers.Remove("Origin");
        crossSite.Headers.Add("Origin", "https://evil.example");
        using var forged = await alice.SendAsync(crossSite);
        Assert.Equal(HttpStatusCode.Forbidden, forged.StatusCode);

        Assert.Null(await accounts.PollLoginAsync(prompt.DeviceCode, CancellationToken.None));
    }

    [Fact]
    public async Task A_tunnel_with_an_unknown_token_is_refused_with_a_remedy()
    {
        await using var relay = await RelayTestHost.StartAsync("alice");
        await using var tunnel = new RelayTunnel(new RelayTunnelOptions
        {
            RelayUrl = relay.Origin,
            Token = "not-a-token",
            ReviewId = Guid.NewGuid().ToString("N"),
            PlanName = "plan.charter.md",
            LocalAddress = new Uri("http://127.0.0.1:1/"),
            Key = "k",
        });

        var refused = await Assert.ThrowsAsync<RelayRefusedException>(() => tunnel.StartAsync().WaitAsync(TimeSpan.FromSeconds(15)));

        Assert.Contains("charter relay login", refused.Message);
    }

    [Fact]
    public void A_pending_code_expires()
    {
        var clock = new FakeTimeProvider();
        var devices = new DeviceFlow(clock);
        var started = devices.Start("studio")!;

        clock.Advance(DeviceFlow.Lifetime + TimeSpan.FromSeconds(1));

        Assert.Null(devices.MachineFor(started.UserCode));
        Assert.False(devices.Approve(started.UserCode, "alice", _ => "token"));
        Assert.Equal(DevicePollState.Gone, devices.Poll(started.DeviceCode).State);
    }

    [Fact]
    public void The_user_code_alone_yields_no_token()
    {
        var devices = new DeviceFlow(new FakeTimeProvider());
        var started = devices.Start("studio")!;
        Assert.True(devices.Approve(started.UserCode.ToLowerInvariant().Replace("-", " "), "alice", _ => "token"));

        Assert.Equal(DevicePollState.Gone, devices.Poll(started.UserCode).State);
        Assert.Equal("token", devices.Poll(started.DeviceCode).Token);
    }

    [Fact]
    public void The_state_file_survives_a_restart_and_holds_only_a_hash_of_the_token()
    {
        var directory = Path.Combine(Path.GetTempPath(), "charter-relay-store-" + Guid.NewGuid().ToString("N"));
        try
        {
            var token = new RelayStore(directory).CreateMachine("alice", "studio")!;
            new RelayStore(directory).ClaimReview("0123456789abcdef", "alice", "plan.charter.md");

            var reopened = new RelayStore(directory);
            Assert.Equal("alice", reopened.FindMachine(token)?.Login);
            Assert.Equal(ClaimResult.OwnedByAnother, reopened.ClaimReview("0123456789abcdef", "bob", "x"));
            Assert.Equal(ClaimResult.Claimed, reopened.ClaimReview("0123456789abcdef", "Alice", "plan.charter.md"));
            Assert.DoesNotContain(token, File.ReadAllText(Path.Combine(directory, "relay-state.json")));
        }
        finally
        {
            Directory.Delete(directory, recursive: true);
        }
    }

    [Theory]
    [InlineData("https://charter.example.com", "https://charter.example.com/")]
    [InlineData("https://charter.example.com/some/path", "https://charter.example.com/")]
    [InlineData("http://127.0.0.1:5000", "http://127.0.0.1:5000/")]
    [InlineData("http://localhost:5000/", "http://localhost:5000/")]
    public void A_relay_url_is_reduced_to_its_origin(string typed, string expected) =>
        Assert.Equal(expected, RelayAccountClient.ParseRelayUrl(typed)?.ToString());

    [Theory]
    [InlineData("http://charter.example.com")] // a token must not cross a network in the clear
    [InlineData("charter.example.com")]
    [InlineData("ftp://charter.example.com")]
    [InlineData("https://charter.example.com/?x=1")]
    [InlineData("")]
    public void A_relay_url_that_is_not_safe_to_use_is_refused(string typed) =>
        Assert.Null(RelayAccountClient.ParseRelayUrl(typed));

    private static HttpRequestMessage Approve(RelayTestHost relay, string userCode)
    {
        var request = new HttpRequestMessage(HttpMethod.Post, "/device")
        {
            Content = new FormUrlEncodedContent(new Dictionary<string, string> { ["code"] = userCode }),
        };
        request.Headers.Add("Origin", relay.OriginHeader);
        return request;
    }
}
