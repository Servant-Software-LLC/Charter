using System.Net;
using Charter.Server;
using Xunit;

namespace Charter.Browser.Tests;

/// <summary>
/// Charter #233's user-facing half: when the review server dies mid-review, the page must SAY so. It used to
/// go on showing "saved, not yet sent" for every answer, with nothing to tell the reviewer that nothing ever
/// would be sent.
/// </summary>
public sealed partial class ReviewLoopBrowserTests
{
    [SkippableFact]
    public async Task When_the_review_server_stops_the_page_says_so()
    {
        var planPath = NewPlanPath("server-lost");
        await File.WriteAllTextAsync(planPath, "# Server Lost Plan\n\nA paragraph.\n");

        var session = ReviewSession.Create(planPath);
        var server = ReviewServer.Start(
            session, new ReviewServerOptions { BindAddress = IPAddress.Loopback, Port = 0 });

        try
        {
            var launched = await TryLaunchAsync();
            Skip.If(launched is null, $"{BrowserEngine.Name}/Playwright unavailable on this host.");

            await using var browser = launched!.Browser;
            var page = (await NewInstrumentedPageAsync(launched)).Page;
            await page.GotoAsync(session.CapabilityUrl(server.Address));
            await WaitForEventAsync(page, "list-loaded");

            var banner = page.Locator("[data-charter-ui='server-lost-banner']");
            Assert.Equal(0, await banner.CountAsync());

            server.Dispose();

            await banner.WaitForAsync(new() { Timeout = 20000 });
            Assert.Contains("charter review", await banner.InnerTextAsync());
            Assert.Equal("alert", await banner.GetAttributeAsync("role"));
        }
        finally
        {
            server.Dispose();
            Cleanup(planPath);
        }
    }
}
