using System.Net;
using Charter.Server;
using Microsoft.Playwright;
using Xunit;

namespace Charter.Browser.Tests;

/// <summary>
/// Charter #273, in a real engine: CLICKING a relative link on the review page lands on the linked file. The
/// HTTP-level facts (<c>LinkedFileServeTests</c>) prove the server honours the cookie; only a browser proves
/// the browser SENDS it on a navigation, which is the whole fix.
/// </summary>
public sealed partial class ReviewLoopBrowserTests
{
    [SkippableFact]
    public async Task Clicking_a_relative_link_on_the_review_page_opens_the_linked_file()
    {
        var dir = Path.Combine(Path.GetTempPath(), "charter-relink-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(dir);
        var planPath = Path.Combine(dir, "plan.charter.md");
        await File.WriteAllTextAsync(planPath, "# Linking Plan\n\nSee [the sibling](other.md).\n");
        await File.WriteAllTextAsync(Path.Combine(dir, "other.md"), "# Sibling Reached\n\nBody.\n");

        var session = ReviewSession.Create(planPath);
        using var server = ReviewServer.Start(
            session, new ReviewServerOptions { BindAddress = IPAddress.Loopback, Port = 0 });

        try
        {
            var launched = await TryLaunchAsync();
            Skip.If(launched is null, $"{BrowserEngine.Name}/Playwright unavailable on this host.");

            await using var browser = launched!.Browser;
            var page = (await NewInstrumentedPageAsync(launched)).Page;

            await page.GotoAsync(session.CapabilityUrl(server.Address));
            await page.GetByRole(AriaRole.Link, new() { Name = "the sibling" }).ClickAsync();
            // Wait for the linked page's CONTENT, not WaitForURLAsync: that also waits for a `load` event, which
            // Playwright can miss when a fast page finishes loading as the wait begins, and then never returns.
            await page.Locator("h1", new() { HasText = "Sibling Reached" }).WaitForAsync(new() { Timeout = 20000 });
            Assert.EndsWith("/other.md", new Uri(page.Url).AbsolutePath);
        }
        finally
        {
            try
            {
                Directory.Delete(dir, recursive: true);
            }
            catch (IOException)
            {
            }
        }
    }
}
