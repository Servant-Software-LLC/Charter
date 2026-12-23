using System.Net;
using System.Text;
using System.Text.Json;
using Xunit;

namespace Charter.Relay.Tests;

/// <summary>
/// Charter #279, end to end with no browser: a signed-in owner's requests reach the loopback review server
/// through the real relay and a real tunnel, and nobody else's do.
/// </summary>
public sealed class RelayForwardingTests
{
    [Fact]
    public async Task The_public_url_carries_the_review_id_and_no_key()
    {
        await using var relay = await RelayTestHost.StartAsync("alice");
        await using var review = await RelayedReview.StartAsync(relay, "alice");
        await review.DisconnectAsync();

        var publicUrl = await review.ConnectAsync();

        Assert.Equal(new Uri(relay.Origin, review.PublicPath).ToString(), publicUrl);
        Assert.DoesNotContain(review.Key, publicUrl);
    }

    [Fact]
    public async Task A_signed_in_owner_gets_the_review_page()
    {
        await using var relay = await RelayTestHost.StartAsync("alice");
        await using var review = await RelayedReview.StartAsync(relay, "alice");
        using var alice = relay.Client("alice");

        using var response = await alice.GetAsync(review.PublicPath);
        var html = await response.Content.ReadAsStringAsync();

        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        Assert.Contains("Relayed Plan", html);
        Assert.Contains("charter-annotate", html, StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public async Task The_address_without_a_trailing_slash_redirects_so_relative_links_resolve()
    {
        await using var relay = await RelayTestHost.StartAsync("alice");
        await using var review = await RelayedReview.StartAsync(relay, "alice");
        using var alice = relay.Client("alice");

        using var response = await alice.GetAsync(review.PublicPath.TrimEnd('/'));

        Assert.Equal(HttpStatusCode.Redirect, response.StatusCode);
        Assert.Equal(review.PublicPath, response.Headers.Location!.OriginalString);
    }

    [Fact]
    public async Task A_linked_file_beside_the_plan_is_served_through_the_relay()
    {
        await using var relay = await RelayTestHost.StartAsync("alice");
        await using var review = await RelayedReview.StartAsync(relay, "alice", "# Plan\n\nSee [the sibling](other.md).\n");
        await File.WriteAllTextAsync(Path.Combine(Path.GetDirectoryName(review.PlanPath)!, "other.md"), "# Sibling Reached\n");
        using var alice = relay.Client("alice");

        using var response = await alice.GetAsync(review.PublicPath + "other.md");

        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        Assert.Contains("Sibling Reached", await response.Content.ReadAsStringAsync());
    }

    [Fact]
    public async Task An_answer_posted_through_the_relay_reaches_the_loopback_queue()
    {
        await using var relay = await RelayTestHost.StartAsync("alice");
        await using var review = await RelayedReview.StartAsync(relay, "alice");
        using var alice = relay.Client("alice");

        using var post = new HttpRequestMessage(HttpMethod.Post, review.PublicPath + "api/relay/answers")
        {
            Content = new StringContent(
                """{"questionId":"q1","mode":"single","values":["A"],"target":"human"}""", Encoding.UTF8, "application/json"),
        };
        post.Headers.Add("Origin", relay.OriginHeader);
        using var posted = await alice.SendAsync(post);
        Assert.True(posted.IsSuccessStatusCode, $"POST through the relay returned {(int)posted.StatusCode}");

        // The agent's side, on loopback with the real key: the answer is there to drain.
        using var loopback = new HttpClient();
        var queued = await loopback.GetStringAsync(new Uri(review.Server.Address, $"api/answers?key={review.Key}"));
        using var answers = JsonDocument.Parse(queued);
        Assert.Equal("q1", answers.RootElement[0].GetProperty("questionId").GetString());
    }

    [Fact]
    public async Task A_live_event_arrives_through_the_relay_while_the_response_is_still_open()
    {
        await using var relay = await RelayTestHost.StartAsync("alice");
        await using var review = await RelayedReview.StartAsync(relay, "alice");
        using var alice = relay.Client("alice");
        alice.Timeout = Timeout.InfiniteTimeSpan;
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(30));

        using var response = await alice.GetAsync(
            review.PublicPath + "events?key=relay", HttpCompletionOption.ResponseHeadersRead, timeout.Token);
        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        Assert.Equal("text/event-stream", response.Content.Headers.ContentType?.MediaType);

        await using var stream = await response.Content.ReadAsStreamAsync(timeout.Token);
        using var reader = new StreamReader(stream);

        // Editing the plan makes the server push a reload event. It must reach us without the stream ending.
        await File.AppendAllTextAsync(review.PlanPath, "\nAn edit made during review.\n", timeout.Token);

        string? line;
        do
        {
            line = await reader.ReadLineAsync(timeout.Token);
            Assert.NotNull(line);
        }
        while (!line.StartsWith("data:", StringComparison.Ordinal) && !line.StartsWith("event:", StringComparison.Ordinal));
    }

    [Fact]
    public async Task Signed_out_a_known_review_and_an_unknown_one_answer_identically()
    {
        await using var relay = await RelayTestHost.StartAsync("alice");
        await using var review = await RelayedReview.StartAsync(relay, "alice");
        using var stranger = relay.Client(null);
        var unknownPath = $"/r/{Guid.NewGuid():N}/";

        foreach (var accept in new[] { "text/html", "application/json" })
        {
            var known = await Describe(stranger, review.PublicPath, accept);
            var unknown = await Describe(stranger, unknownPath, accept);

            Assert.DoesNotContain("Relayed Plan", known.Body);
            Assert.Equal(unknown.Status, known.Status);
            Assert.Equal(unknown.Body, known.Body);
            Assert.Equal(
                unknown.Location?.Replace(Uri.EscapeDataString(unknownPath), "PATH"),
                known.Location?.Replace(Uri.EscapeDataString(review.PublicPath), "PATH"));
        }
    }

    [Fact]
    public async Task Another_signed_in_account_cannot_open_or_detect_the_review()
    {
        await using var relay = await RelayTestHost.StartAsync("alice", "bob");
        await using var review = await RelayedReview.StartAsync(relay, "alice");
        using var bob = relay.Client("bob");

        var foreign = await Describe(bob, review.PublicPath, "text/html");
        var unknown = await Describe(bob, $"/r/{Guid.NewGuid():N}/", "text/html");

        Assert.Equal(HttpStatusCode.NotFound, foreign.Status);
        Assert.Equal(unknown.Body, foreign.Body);
    }

    [Fact]
    public async Task An_account_removed_from_the_allow_list_is_locked_out()
    {
        await using var relay = await RelayTestHost.StartAsync("alice");
        await using var review = await RelayedReview.StartAsync(relay, "alice");
        using var mallory = relay.Client("mallory");

        using var response = await mallory.GetAsync(review.PublicPath);

        Assert.NotEqual(HttpStatusCode.OK, response.StatusCode);
        Assert.DoesNotContain("Relayed Plan", await response.Content.ReadAsStringAsync());
    }

    [Fact]
    public async Task A_second_account_cannot_claim_a_review_id_that_is_taken()
    {
        await using var relay = await RelayTestHost.StartAsync("alice", "bob");
        await using var review = await RelayedReview.StartAsync(relay, "alice");

        var refused = await Assert.ThrowsAsync<Charter.Server.RelayRefusedException>(
            () => RelayedReview.StartAsync(relay, "bob", reviewId: review.Options.ReviewId));

        Assert.Contains("another account", refused.Message);
    }

    [Fact]
    public async Task A_state_changing_request_from_another_origin_is_refused_by_the_relay()
    {
        await using var relay = await RelayTestHost.StartAsync("alice");
        await using var review = await RelayedReview.StartAsync(relay, "alice");
        using var alice = relay.Client("alice");

        foreach (var origin in new[] { "https://evil.example", null })
        {
            using var post = new HttpRequestMessage(HttpMethod.Post, review.PublicPath + "api/relay/answers")
            {
                Content = new StringContent(
                    """{"questionId":"q1","mode":"single","values":["A"],"target":"human"}""", Encoding.UTF8, "application/json"),
            };
            if (origin is not null)
            {
                post.Headers.Add("Origin", origin);
            }

            using var response = await alice.SendAsync(post);
            Assert.Equal(HttpStatusCode.Forbidden, response.StatusCode);
        }
    }

    [Fact]
    public async Task The_routes_only_the_local_agent_uses_are_not_reachable_through_the_relay()
    {
        await using var relay = await RelayTestHost.StartAsync("alice");
        await using var review = await RelayedReview.StartAsync(relay, "alice");
        using var alice = relay.Client("alice");

        using var drain = await alice.GetAsync(review.PublicPath + "api/poll?key=relay&wait=0");
        using var peek = await alice.GetAsync(review.PublicPath + "api/answers?key=relay");
        using var ack = new HttpRequestMessage(HttpMethod.Post, review.PublicPath + "api/relay/answers/ack?count=1");
        ack.Headers.Add("Origin", relay.OriginHeader);
        using var acked = await alice.SendAsync(ack);

        Assert.Equal(HttpStatusCode.NotFound, drain.StatusCode);
        Assert.Equal(HttpStatusCode.NotFound, peek.StatusCode);
        Assert.Equal(HttpStatusCode.NotFound, acked.StatusCode);
    }

    [Fact]
    public async Task While_the_authoring_machine_is_offline_the_owner_sees_the_offline_page_and_the_link_survives()
    {
        await using var relay = await RelayTestHost.StartAsync("alice");
        await using var review = await RelayedReview.StartAsync(relay, "alice");
        using var alice = relay.Client("alice");

        await review.DisconnectAsync();
        var offline = await WaitFor(alice, review.PublicPath, HttpStatusCode.ServiceUnavailable);
        Assert.Contains("offline", offline, StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotContain("Relayed Plan", offline);

        var publicUrl = await review.ConnectAsync();
        Assert.EndsWith(review.PublicPath, publicUrl);
        Assert.Contains("Relayed Plan", await WaitFor(alice, review.PublicPath, HttpStatusCode.OK));
    }

    [Fact]
    public async Task A_request_body_over_the_limit_is_refused_and_never_forwarded()
    {
        await using var relay = await RelayTestHost.StartAsync("alice");
        await using var review = await RelayedReview.StartAsync(relay, "alice");
        using var alice = relay.Client("alice");

        using var post = new HttpRequestMessage(HttpMethod.Post, review.PublicPath + "api/relay/answers")
        {
            Content = new ByteArrayContent(new byte[Charter.Tunnel.TunnelProtocol.MaxRequestBodyBytes + 1]),
        };
        post.Headers.Add("Origin", relay.OriginHeader);
        using var response = await alice.SendAsync(post);

        Assert.Equal(HttpStatusCode.RequestEntityTooLarge, response.StatusCode);
    }

    private static async Task<(HttpStatusCode Status, string Body, string? Location)> Describe(
        HttpClient client, string path, string accept)
    {
        using var request = new HttpRequestMessage(HttpMethod.Get, path);
        request.Headers.Add("Accept", accept);
        using var response = await client.SendAsync(request);
        return (response.StatusCode, await response.Content.ReadAsStringAsync(), response.Headers.Location?.OriginalString);
    }

    // The relay notices a closed tunnel when its receive loop ends, which is a moment after the close.
    private static async Task<string> WaitFor(HttpClient client, string path, HttpStatusCode expected)
    {
        var deadline = DateTime.UtcNow.AddSeconds(15);
        while (true)
        {
            using var response = await client.GetAsync(path);
            if (response.StatusCode == expected)
            {
                return await response.Content.ReadAsStringAsync();
            }

            Assert.True(DateTime.UtcNow < deadline, $"still {(int)response.StatusCode}, expected {(int)expected}");
            await Task.Delay(50);
        }
    }
}
