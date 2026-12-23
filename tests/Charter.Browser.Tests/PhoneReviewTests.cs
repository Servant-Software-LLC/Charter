using System.Net;
using Charter.Server;
using Microsoft.Playwright;
using Xunit;

namespace Charter.Browser.Tests;

/// <summary>
/// Charter #279: the whole review round on a phone, with touch and nothing else. An iPhone-sized touch context,
/// where every gesture is a tap.
/// </summary>
public sealed partial class ReviewLoopBrowserTests
{
    private const int PhoneWidth = 390;
    private const int PhoneHeight = 844;

    private const string PhonePlan =
        "# Phone Plan\n\n" +
        "A first paragraph to comment on.\n\n" +
        "See [the sibling](other.md) and `src/a/very/long/path/that/cannot/break/anywhere/at/all/Because.It.Has.No.Spaces.cs`.\n\n" +
        "| Option | Cost | Benefit | Risk | Owner |\n|---|---|---|---|---|\n" +
        "| Alpha option | low | a fairly wordy benefit | some | someone |\n\n" +
        ":::question\n" +
        "{ \"id\": \"q-phone\", \"title\": \"Which one?\", \"mode\": \"single\", " +
        "\"options\": [\"Red\", \"Blue\"], \"recommended\": \"Red\", \"target\": \"human\" }\n" +
        ":::\n\n" +
        "Last paragraph, near the bottom.\n";

    private static BrowserNewContextOptions Phone() => new()
    {
        ViewportSize = new ViewportSize { Width = PhoneWidth, Height = PhoneHeight },
        HasTouch = true,
        IsMobile = true,
        DeviceScaleFactor = 3,
    };

    [SkippableFact]
    public async Task On_a_phone_a_reviewer_taps_a_block_comments_answers_and_sends()
    {
        await WithPhonePageAsync(async (page, server, session) =>
        {
            // The page fits the screen: wide content scrolls in its own region, never the document.
            Assert.True(await page.EvaluateAsync<int>("() => document.documentElement.scrollWidth") <= PhoneWidth);

            // Tap a block: the composer opens as a sheet on the bottom edge, and does not raise the keyboard.
            await page.Locator("body > p").First.TapAsync();
            var composer = page.Locator(Ui("composer"));
            await composer.WaitForAsync();
            var sheet = (await composer.BoundingBoxAsync())!;
            Assert.Equal(0, sheet.X, 1.0);
            Assert.Equal(PhoneWidth, sheet.Width, 1.0);
            Assert.Equal(PhoneHeight, sheet.Y + sheet.Height, 1.0);
            Assert.NotEqual("TEXTAREA", await page.EvaluateAsync<string>("() => document.activeElement.tagName"));
            Assert.Contains("first paragraph", await page.InnerTextAsync(Ui("composer-context")));
            Assert.False(await page.IsVisibleAsync(Ui("composer-hint")));

            await page.Locator(Ui("composer-input")).TapAsync();
            await page.FillAsync(Ui("composer-input"), "Say which one.");
            await AssertFingerSizedAsync(page, Ui("composer-save"));
            await page.Locator(Ui("composer-save")).TapAsync();
            await WaitForEventAsync(page, "submitted");

            // The note's badge sits in the margin without making the page wider than the screen.
            await page.Locator("body > p > .charter-annotation-badge").WaitForAsync();
            Assert.True(await page.EvaluateAsync<int>("() => document.documentElement.scrollWidth") <= PhoneWidth);

            // Saving leaves the plan in view, and the count says the note registered.
            Assert.False(await page.IsVisibleAsync(Ui("panel")));
            Assert.Contains("1", await page.InnerTextAsync(Ui("panel-toggle")));

            // Answering is a tap on the control, and never opens a note.
            await page.Locator(Control("q-phone", "input[type=radio][value=\"Blue\"]")).TapAsync();
            Assert.Equal(0, await composer.CountAsync());
            await page.Locator("form.question .question-submit").TapAsync();
            Assert.Equal(new[] { "Blue" }, await WaitForAnswerValuesAsync(server, session, "q-phone"));

            // The panel is a sheet too, and the round can be sent from it.
            await page.Locator(Ui("panel-toggle")).TapAsync();
            var panel = (await page.Locator(Ui("panel")).BoundingBoxAsync())!;
            Assert.Equal(PhoneWidth, panel.Width, 1.0);
            Assert.Equal(PhoneHeight, panel.Y + panel.Height, 1.0);
            Assert.True(panel.Height <= (PhoneHeight * 0.75) + 1, $"the sheet is {panel.Height}px tall");
            await AssertFingerSizedAsync(page, Ui("send-to-agent"));
            await page.Locator(Ui("send-to-agent")).TapAsync();
            await WaitForEventAsync(page, "round-sent");
            Assert.True(await RoundIsSubmittedAsync(server, session));
        });
    }

    [SkippableFact]
    public async Task On_a_phone_a_tap_moves_an_empty_note_but_never_replaces_a_half_written_one()
    {
        await WithPhonePageAsync(async (page, _, _) =>
        {
            await page.Locator("h1").TapAsync();
            await page.Locator(Ui("composer")).WaitForAsync();
            Assert.Contains("Phone Plan", await page.InnerTextAsync(Ui("composer-context")));

            // Nothing written yet: tapping another block is a change of mind.
            await page.Locator("body > p").First.TapAsync();
            Assert.Contains("first paragraph", await page.InnerTextAsync(Ui("composer-context")));

            // Something written: the same tap must not throw it away.
            await page.FillAsync(Ui("composer-input"), "Half a thought");
            await page.Locator("h1").TapAsync();
            Assert.Equal("Half a thought", await page.InputValueAsync(Ui("composer-input")));
            Assert.Contains("first paragraph", await page.InnerTextAsync(Ui("composer-context")));
        });
    }

    [SkippableFact]
    public async Task On_a_phone_a_block_tapped_under_the_sheet_is_brought_above_it()
    {
        await WithPhonePageAsync(async (page, _, _) =>
        {
            var last = page.Locator("body > p", new() { HasText = "Last paragraph, near the bottom." });
            // Put the block low on the screen, where the sheet will cover it.
            await last.EvaluateAsync("el => window.scrollBy(0, el.getBoundingClientRect().bottom - window.innerHeight + 90)");
            await last.TapAsync();
            await page.Locator(Ui("composer")).WaitForAsync();

            var block = (await last.BoundingBoxAsync())!;
            var sheet = (await page.Locator(Ui("composer")).BoundingBoxAsync())!;
            Assert.True(block.Y + block.Height <= sheet.Y, $"block ends at {block.Y + block.Height}, sheet starts at {sheet.Y}");
        }, PhonePlan + string.Concat(Enumerable.Repeat("\nFiller to make the page scroll.\n", 40)));
    }

    [SkippableFact]
    public async Task On_a_phone_a_wide_diagram_expands_to_readable_size_and_back()
    {
        const string Wide = "# Wide\n\n:::diagram\nflowchart LR\n" +
            "  A[Mac Studio session] --> B[Loopback server] --> C[Tunnel client] --> D[Relay on the VPS] --> E[Sign in]" +
            " --> F[Phone browser] --> G[The reviewer reads it]\n:::\n";

        await WithPhonePageAsync(async (page, _, _) =>
        {
            await WaitForEventAsync(page, "diagram-zoomable");

            // In the column only Expand shows, on the screen and clear of the diagram.
            var expand = page.Locator(Ui("diagram-expand"));
            Assert.False(await page.IsVisibleAsync(Ui("diagram-zoom-in")));
            var button = (await expand.BoundingBoxAsync())!;
            var small = (await page.Locator("pre.mermaid svg").BoundingBoxAsync())!;
            Assert.True(button.X >= 0 && button.X + button.Width <= PhoneWidth);
            Assert.True(button.Y + button.Height <= small.Y, "the Expand button covers the diagram");

            await expand.TapAsync();
            await WaitForEventAsync(page, "diagram-expanded");
            var large = (await page.Locator("pre.mermaid svg").BoundingBoxAsync())!;
            Assert.True(large.Width > PhoneWidth * 1.5, $"expanded diagram is only {large.Width}px wide");
            Assert.True(await page.IsVisibleAsync(Ui("diagram-zoom-out")));
            var bar = (await page.Locator(Ui("diagram-zoom")).BoundingBoxAsync())!;
            Assert.True(bar.X >= 0 && bar.X + bar.Width <= PhoneWidth, $"zoom bar runs to {bar.X + bar.Width}px");

            await expand.TapAsync();
            var again = (await page.Locator("pre.mermaid svg").BoundingBoxAsync())!;
            Assert.Equal(small.Width, again.Width, 1.0);
        }, Wide);
    }

    [SkippableFact]
    public async Task On_a_phone_a_tapped_link_opens_the_link_not_a_note()
    {
        await WithPhonePageAsync(async (page, _, _) =>
        {
            await page.GetByRole(AriaRole.Link, new() { Name = "the sibling" }).TapAsync();
            await page.Locator("h1", new() { HasText = "Sibling Reached" }).WaitForAsync(new() { Timeout = 20000 });
        });
    }

    [SkippableFact]
    public async Task With_a_mouse_a_plain_click_still_opens_no_note()
    {
        await WithPhonePageAsync(async (page, _, _) =>
        {
            await page.Locator("body > p").First.ClickAsync();
            Assert.Equal(0, await page.Locator(Ui("composer")).CountAsync());
        }, contextOptions: new BrowserNewContextOptions { HasTouch = true });
    }

    private static async Task AssertFingerSizedAsync(IPage page, string selector)
    {
        var box = (await page.Locator(selector).BoundingBoxAsync())!;
        Assert.True(box.Height >= 43.5 && box.Width >= 43.5, $"{selector} is {box.Width}x{box.Height}, too small to tap");
    }

    private static async Task WithPhonePageAsync(
        Func<IPage, ReviewServer, ReviewSession, Task> body, string plan = PhonePlan,
        BrowserNewContextOptions? contextOptions = null)
    {
        var directory = Path.Combine(Path.GetTempPath(), "charter-phone-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(directory);
        var planPath = Path.Combine(directory, "plan.charter.md");
        await File.WriteAllTextAsync(planPath, plan);
        await File.WriteAllTextAsync(Path.Combine(directory, "other.md"), "# Sibling Reached\n\nBody.\n");

        var session = ReviewSession.Create(planPath);
        using var server = ReviewServer.Start(
            session, new ReviewServerOptions { BindAddress = IPAddress.Loopback, Port = 0 });
        try
        {
            var launched = await TryLaunchAsync();
            Skip.If(launched is null, $"{BrowserEngine.Name}/Playwright unavailable on this host.");

            await using var browser = launched!.Browser;
            var instrumented = await NewInstrumentedPageAsync(launched, contextOptions ?? Phone());
            await instrumented.Page.GotoAsync(
                session.CapabilityUrl(server.Address), new PageGotoOptions { WaitUntil = WaitUntilState.Load });
            await WaitForEventAsync(instrumented.Page, "ready");
            await WaitForEventAsync(instrumented.Page, "list-loaded");
            await body(instrumented.Page, server, session);
            AssertNoBrowserErrors(instrumented);
        }
        finally
        {
            CleanupDirectory(directory);
        }
    }
}
