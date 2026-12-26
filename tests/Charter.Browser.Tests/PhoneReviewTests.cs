using System.Net;
using Charter.Core;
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

            // The panel takes the whole screen, and the round can be sent from it.
            await page.Locator(Ui("panel-toggle")).TapAsync();
            var panel = (await page.Locator(Ui("panel")).BoundingBoxAsync())!;
            Assert.Equal(PhoneWidth, panel.Width, 1.0);
            Assert.Equal(PhoneHeight, panel.Y + panel.Height, 1.0);
            Assert.Equal(PhoneHeight, panel.Height, 1.0);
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
    public async Task On_a_phone_the_notes_are_readable_and_answerable_with_an_agent_listening()
    {
        await WithPhonePageAsync(async (page, server, session) =>
        {
            const string First = "The first note, long enough to wrap: say which of the two options this paragraph "
                + "means, and why the other one was left out.";
            await AnnotateAsync(page, "body > p:nth-of-type(1)", First);
            await AnnotateAsync(page, "body > p:nth-of-type(2)", "Second note.");
            await AnnotateAsync(page, "body > p:last-of-type", "Third and last note.");

            // An agent has taken the notes and is waiting for more: the state that offers the breakdown command on a desktop.
            await DrainAnnotationsAsync(server, session);
            using var http = new HttpClient();
            using var listening = new CancellationTokenSource();
            var poll = http.GetAsync(
                new Uri(server.Address, "api/poll?key=" + Uri.EscapeDataString(session.Key.Value)), listening.Token);
            await page.Locator(Ui("breakdown-command")).WaitForAsync(new() { State = WaitForSelectorState.Attached });
            await page.Locator(Ui("panel-toggle")).TapAsync();

            // Without scrolling: the whole first note, the title and Send. No offer that needs a terminal.
            var header = (await page.Locator(Ui("panel-header")).BoundingBoxAsync())!;
            var send = (await page.Locator(Ui("panel-actions")).BoundingBoxAsync())!;
            var first = (await page.Locator(Ui("item-note")).First.BoundingBoxAsync())!;
            Assert.Equal(First, await page.Locator(Ui("item-note")).First.InnerTextAsync());
            Assert.True(first.Y >= header.Y + header.Height && first.Y + first.Height <= send.Y,
                $"the first note spans {first.Y}-{first.Y + first.Height}; it has {header.Y + header.Height}-{send.Y}");
            Assert.Equal(PhoneHeight, send.Y + send.Height, 1.0);
            Assert.True(send.Height <= 80, $"the Send row is {send.Height}px tall");
            Assert.False(await page.IsVisibleAsync(Ui("breakdown-command")));

            // A tap on a note's text does not leave the notes.
            await page.Locator(Ui("item-note")).First.TapAsync();
            Assert.True(await page.IsVisibleAsync(Ui("panel")));

            // Answering the last note with the keyboard up: the note stays readable above the reply box.
            await page.Locator(Ui("item-reply-btn")).Last.TapAsync();
            await page.Locator(Ui("composer")).WaitForAsync();
            await page.EvaluateAsync("() => window.raiseKeyboard(336)");
            var sheet = (await page.Locator(Ui("composer")).BoundingBoxAsync())!;
            Assert.Equal(PhoneHeight - 336, sheet.Y + sheet.Height, 1.0);
            var note = (await page.Locator(Ui("item-note")).Last.BoundingBoxAsync())!;
            Assert.True(note.Y >= header.Height && note.Y + note.Height <= sheet.Y,
                $"the answered note spans {note.Y}-{note.Y + note.Height}; the reply box starts at {sheet.Y}");

            await listening.CancelAsync();
            await Assert.ThrowsAnyAsync<OperationCanceledException>(() => poll);
        });
    }

    [SkippableFact]
    public async Task On_a_phone_an_answer_written_into_the_plan_does_not_move_the_reader()
    {
        // A diagram ABOVE the question: it renders after the reload, and pushes everything below it down.
        var filler = string.Concat(Enumerable.Range(1, 30).Select(i => $"\nParagraph number {i} of the plan.\n"));
        var plan = "# Long\n" + filler + "\n:::diagram\nflowchart TD\n  A --> B --> C --> D\n:::\n" + filler.Replace("number", "part")
            + "\n:::question\n{ \"id\": \"q-place\", \"title\": \"Which?\", \"mode\": \"single\", "
            + "\"options\": [\"Red\", \"Blue\"], \"target\": \"human\" }\n:::\n" + filler.Replace("number", "piece");

        await WithPhonePageAsync(async (page, server, session) =>
        {
            await page.Locator("pre.mermaid svg").WaitForAsync();
            var blue = page.Locator(Control("q-place", "input[type=radio][value=\"Blue\"]"));
            await blue.EvaluateAsync("el => window.scrollBy(0, el.getBoundingClientRect().top - 300)");
            await blue.TapAsync();
            await page.Locator("form.question .question-submit").TapAsync();
            await WaitForAnswerValuesAsync(server, session, "q-place");
            var before = (await blue.BoundingBoxAsync())!.Y;

            // What `charter poll --apply` does: the answer goes into the plan, and the page reloads itself.
            var text = await File.ReadAllTextAsync(session.SourcePath);
            await File.WriteAllTextAsync(session.SourcePath, text.Replace("\"target\"", "\"answer\": [\"Blue\"], \"target\""));
            await WaitForEventAsync(page, "place-restored");
            await page.Locator("pre.mermaid svg").WaitForAsync();

            await AssertStaysAtAsync(blue, before);

            // From the reader's first touch on, the place is theirs.
            await page.Locator("h1").EvaluateAsync("() => { window.dispatchEvent(new Event('touchstart')); window.scrollTo(0, 0); }");
            await page.Locator("h1").EvaluateAsync("el => { el.style.paddingBottom = '50px'; }");
            await Task.Delay(200);
            Assert.Equal(0, await page.EvaluateAsync<int>("() => Math.round(window.scrollY)"));
        }, plan);
    }

    // Reads the position until it has held still, so a late layout shift is part of what is measured.
    private static async Task AssertStaysAtAsync(ILocator element, double expected)
    {
        var last = double.NaN;
        for (var steady = 0; steady < 5;)
        {
            var now = (await element.BoundingBoxAsync())!.Y;
            steady = Math.Abs(now - last) < 0.5 ? steady + 1 : 0;
            last = now;
            await Task.Delay(100);
        }

        Assert.True(Math.Abs(last - expected) <= 40, $"it was at {expected}px and is now at {last}px");
    }

    private static async Task AnnotateAsync(IPage page, string selector, string note)
    {
        await page.Locator(selector).TapAsync();
        await page.FillAsync(Ui("composer-input"), note);
        var before = await CountEventsAsync(page, "submitted");
        await page.Locator(Ui("composer-save")).TapAsync();
        await WaitForEventCountAsync(page, "submitted", before + 1);
    }

    // Playwright has no on-screen keyboard. This stands in for what iOS does: the visual viewport shrinks from
    // the bottom while the layout viewport, which position:fixed is laid out against, keeps its height.
    private const string FakeKeyboard = """
        (() => {
          const view = new EventTarget();
          view.scale = 1; view.offsetTop = 0; let keyboard = 0;
          Object.defineProperty(view, 'height', { get: () => window.innerHeight - keyboard });
          Object.defineProperty(window, 'visualViewport', { get: () => view, configurable: true });
          window.raiseKeyboard = height => { keyboard = height; view.dispatchEvent(new Event('resize')); };
        })();
        """;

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
            session,
            new ReviewServerOptions
            {
                BindAddress = IPAddress.Loopback,
                Port = 0,
                // As `charter review` runs it: without a log, a note leaves the list the moment an agent takes it.
                ReviewLog = new ReviewLogWriter(planPath, new ReviewAuthor("Alice Ng", "alice@example.com")),
            });
        try
        {
            var launched = await TryLaunchAsync();
            Skip.If(launched is null, $"{BrowserEngine.Name}/Playwright unavailable on this host.");

            await using var browser = launched!.Browser;
            var instrumented = await NewInstrumentedPageAsync(launched, contextOptions ?? Phone());
            await instrumented.Page.AddInitScriptAsync(FakeKeyboard);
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
