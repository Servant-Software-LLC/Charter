using Xunit;

namespace Charter.Server.Tests;

/// <summary>
/// The two pure decisions the relay tunnel makes on every replayed request (Charter #279): where the real
/// capability key is substituted, and which routes a browser may reach at all.
/// </summary>
public sealed class RelayTunnelUnitTests
{
    private const string Key = "REALKEY";

    [Theory]
    [InlineData("/", "/")]
    [InlineData("/other.md", "/other.md")]
    [InlineData("/api/relay/prompts", "/api/REALKEY/prompts")]
    [InlineData("/api/relay/annotations/cmt_1/reply", "/api/REALKEY/annotations/cmt_1/reply")]
    [InlineData("/api/annotations?key=relay", "/api/annotations?key=REALKEY")]
    [InlineData("/events?key=relay", "/events?key=REALKEY")]
    [InlineData("/api/review?a=1&key=relay&b=2", "/api/review?a=1&key=REALKEY&b=2")]
    public void The_placeholder_is_swapped_for_the_key_where_the_page_sends_it(string sent, string replayed) =>
        Assert.Equal(replayed, RelayTunnel.SubstituteKey(sent, Key));

    [Theory]
    [InlineData("/api/annotations?key=guess")]           // a guess is passed on as written, and fails the gate
    [InlineData("/api/annotations?key=relayX")]
    [InlineData("/api/annotations?notkey=relay")]
    [InlineData("/relay/notes.md")]                      // a file that happens to be called relay
    [InlineData("/api/guess/prompts")]
    [InlineData("/docs/api/relay/readme.md")]
    public void Nothing_else_is_rewritten(string sent) =>
        Assert.Equal(sent, RelayTunnel.SubstituteKey(sent, Key));

    [Theory]
    [InlineData("GET", "/")]
    [InlineData("GET", "/other.md")]
    [InlineData("GET", "/events?key=relay")]
    [InlineData("GET", "/api/annotations?key=relay")]
    [InlineData("GET", "/api/review-log?key=relay")]
    [InlineData("GET", "/api/review?key=relay")]
    [InlineData("GET", "/api/sessions?key=relay")]
    [InlineData("POST", "/api/relay/prompts")]
    [InlineData("POST", "/api/relay/answers")]
    [InlineData("POST", "/api/relay/review/submit")]
    [InlineData("POST", "/api/relay/annotations/cmt_1/resolve")]
    public void What_the_review_page_calls_is_reachable(string method, string path) =>
        Assert.True(RelayTunnel.IsBrowserRoute(method, path));

    [Theory]
    [InlineData("GET", "/api/poll?key=relay")]
    [InlineData("GET", "/api/poll/?key=relay&wait=0")]
    [InlineData("GET", "/api/answers?key=relay")]
    [InlineData("POST", "/api/relay/answers/ack?count=1")]
    [InlineData("POST", "/api/relay/annotations/ack?sequence=1")]
    [InlineData("POST", "/api/relay/review/ack?sequence=1")]
    public void What_only_the_local_agent_calls_is_not(string method, string path) =>
        Assert.False(RelayTunnel.IsBrowserRoute(method, path));

    [Theory]
    [InlineData("https://charter.example.com/", "wss://charter.example.com/tunnel")]
    [InlineData("http://127.0.0.1:5000/", "ws://127.0.0.1:5000/tunnel")]
    public void The_tunnel_endpoint_follows_the_relay_url(string relay, string endpoint) =>
        Assert.Equal(endpoint, RelayTunnel.TunnelEndpoint(new Uri(relay)).ToString());

    [Fact]
    public void A_plan_keeps_its_review_id_and_two_plans_get_different_ones()
    {
        var directory = Path.Combine(Path.GetTempPath(), "charter-relay-config-" + Guid.NewGuid().ToString("N"));
        try
        {
            var first = RelayConfig.ReviewIdFor(directory, "/plans/a.charter.md");

            Assert.Equal(first, RelayConfig.ReviewIdFor(directory, "/plans/a.charter.md"));
            Assert.NotEqual(first, RelayConfig.ReviewIdFor(directory, "/plans/b.charter.md"));
            Assert.True(Charter.Tunnel.TunnelProtocol.IsValidReviewId(first));
        }
        finally
        {
            Directory.Delete(directory, recursive: true);
        }
    }

    [Fact]
    public void With_no_account_file_there_is_no_relay()
    {
        var directory = Path.Combine(Path.GetTempPath(), "charter-relay-config-" + Guid.NewGuid().ToString("N"));

        Assert.Null(RelayConfig.ReadAccount(directory));
        Assert.False(RelayConfig.DeleteAccount(directory));
    }
}
