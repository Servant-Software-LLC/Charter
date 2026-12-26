using Charter.Relay.Tests;
using Microsoft.Playwright;
using Xunit;

namespace Charter.Browser.Tests;

/// <summary>
/// Charter #279 in a real engine: the SAME review page, opened at its public address on the relay with no
/// key in the URL, loads its queue, saves an answer and follows a live reload. Those three are the page
/// script's GET, POST and long-lived stream, each of which builds its URL from the relay base path; only a
/// browser proves the script, the relay and the tunnel agree on them.
/// </summary>
public sealed partial class ReviewLoopBrowserTests
{
    private const string RelayedPlan =
        "# Relayed In A Browser\n\nA paragraph to review.\n\nSee [the sibling](other.md).\n\n" +
        ":::question\n" +
        "{ \"id\": \"q-colour\", \"title\": \"Which colour?\", \"mode\": \"single\", " +
        "\"options\": [\"Red\", \"Blue\"], \"recommended\": \"Red\", \"target\": \"human\" }\n" +
        ":::\n";

    [SkippableFact]
    public async Task A_review_opened_through_the_relay_loads_answers_and_live_reloads()
    {
        await using var relay = await RelayTestHost.StartAsync("alice");
        await using var review = await RelayedReview.StartAsync(relay, "alice", RelayedPlan);
        await File.WriteAllTextAsync(
            Path.Combine(Path.GetDirectoryName(review.PlanPath)!, "other.md"), "# Sibling Reached\n\nBody.\n");

        var launched = await TryLaunchAsync();
        Skip.If(launched is null, $"{BrowserEngine.Name}/Playwright unavailable on this host.");

        await using var browser = launched!.Browser;
        var instrumented = await NewInstrumentedPageAsync(launched, new BrowserNewContextOptions
        {
            // Sign-in is replaced by this header in the test host; everything after sign-in is production code.
            ExtraHTTPHeaders = new Dictionary<string, string> { [RelayTestHost.LoginHeader] = "alice" },
        });
        var page = instrumented.Page;

        var publicUrl = new Uri(relay.Origin, review.PublicPath).ToString();
        Assert.DoesNotContain("key=", publicUrl);
        await page.GotoAsync(publicUrl, new PageGotoOptions { WaitUntil = WaitUntilState.Load });

        // GET through the relay: the page's queue list loads, so its API URLs carry the base path.
        await WaitForEventAsync(page, "ready");
        await WaitForEventAsync(page, "list-loaded");

        // POST through the relay: the answer lands in the loopback queue the agent drains.
        await page.CheckAsync(Control("q-colour", "input[type=radio][value=\"Blue\"]"));
        await SaveAsync(page, "q-colour");
        Assert.Equal(new[] { "Blue" }, await WaitForAnswerValuesAsync(review.Server, review.Session, "q-colour"));

        // The long-lived stream through the relay: an edit to the plan reaches the open page.
        await File.WriteAllTextAsync(review.PlanPath, RelayedPlan.Replace("A paragraph to review.", "Edited while under review."));
        await page.GetByText("Edited while under review.").WaitForAsync(new() { Timeout = 20000 });

        // A relative link resolves under the review's own path and is served through the same tunnel.
        await page.GetByRole(AriaRole.Link, new() { Name = "the sibling" }).ClickAsync();
        // On content, not WaitForURLAsync: see Clicking_a_relative_link_on_the_review_page_opens_the_linked_file.
        await page.Locator("h1", new() { HasText = "Sibling Reached" }).WaitForAsync(new() { Timeout = 20000 });
        Assert.Equal(review.PublicPath + "other.md", new Uri(page.Url).AbsolutePath);

        // The key never reached the browser: not in any URL it visited, and not in the page it was served.
        Assert.DoesNotContain(review.Key, page.Url);
        await page.GoBackAsync();
        Assert.DoesNotContain(review.Key, await page.ContentAsync());
        AssertNoBrowserErrors(instrumented);
    }

    /// <summary>
    /// Approving a machine through the relay's own form. Only a browser proves this: the relay checks the
    /// <c>Origin</c> header, and a browser sends <c>Origin: null</c> on a form post from a page whose referrer
    /// policy is <c>no-referrer</c>, so the button was refused while every HttpClient test passed.
    /// </summary>
    [SkippableFact]
    public async Task A_machine_is_approved_by_pressing_the_button_in_a_browser()
    {
        await using var relay = await RelayTestHost.StartAsync("alice");
        var launched = await TryLaunchAsync();
        Skip.If(launched is null, $"{BrowserEngine.Name}/Playwright unavailable on this host.");

        await using var browser = launched!.Browser;
        var page = await browser.NewPageAsync(new BrowserNewPageOptions
        {
            ExtraHTTPHeaders = new Dictionary<string, string> { [RelayTestHost.LoginHeader] = "alice" },
        });

        using var http = new HttpClient();
        var accounts = new Charter.Server.RelayAccountClient(http, relay.Origin);
        var prompt = await accounts.StartLoginAsync("studio", CancellationToken.None);
        await page.GotoAsync(prompt.VerifyUrl);
        await page.ClickAsync("button");

        await page.Locator("h1", new() { HasText = "Machine attached" }).WaitForAsync(new() { Timeout = 10000 });
        Assert.Equal("alice", (await accounts.PollLoginAsync(prompt.DeviceCode, CancellationToken.None))?.Login);
    }
}
