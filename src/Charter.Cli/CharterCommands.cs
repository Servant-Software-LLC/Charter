using System.CommandLine;
using System.Diagnostics;
using System.Runtime.InteropServices;
using System.Text.Json;
using Charter.Core;
using Charter.Server;

namespace Charter.Cli;

/// <summary>
/// The ONE enumerable catalog of <c>charter</c>'s verbs, and the builders behind them.
/// </summary>
/// <remarks>
/// <para>
/// <see cref="Commands"/> is the single source of truth: <c>Program.cs</c> dispatches by looping it, and
/// BOTH command lists a user ever sees — the <c>--help</c> banner (<see cref="BannerCommandsLine"/>) and the
/// unknown-verb error on stderr (<see cref="CommandListLine"/>) — are generated from it. Adding a verb to
/// this array is therefore the whole job; there is no second list to remember.
/// </para>
/// <para>
/// That is the fix for Charter #138. Dispatch and the two help surfaces used to be three hand-maintained
/// lists, and both help lists had silently drifted: <c>reply</c> was missing from the banner and <c>recap</c>
/// from both. An agent enumerating Charter's capabilities from <c>charter --help</c> — the consumer that
/// reads help rather than release notes — concluded <c>reply</c> did not exist and wrote its review responses
/// into the plan body instead.
/// </para>
/// <para>
/// Each entry below carries the dispatch rationale that used to sit on its <c>if</c> block in
/// <c>Program.cs</c>, verbatim. Where such a note says a verb is built "parallel to <c>render</c> … so the
/// banner / --version behavior above stays exactly as-is", read it as the original motivation for the
/// per-verb root-command shape: that shape is unchanged, but the banner is now DERIVED from this catalog
/// rather than left undisturbed beside it.
/// </para>
/// </remarks>
internal static class CharterCommands
{
    /// <summary>
    /// Every dispatchable verb, in dispatch order, paired with the builder that produces its root command.
    /// <c>Program.cs</c> matches <c>args[0]</c> against <c>Name</c> and parses the FULL argument list against
    /// <c>Build()</c>'s root (each root hosts a subcommand of the same name).
    /// </summary>
    internal static IReadOnlyList<(string Name, Func<RootCommand> Build)> Commands { get; } =
        new (string Name, Func<RootCommand> Build)[]
        {
            // `charter render <plan.charter.md> -o <out.html>`: read the markdown, render it through Charter.Core, and
            // write the HTML artifact. Parsed with System.CommandLine; only entered for the `render` verb so the
            // banner / --version behavior above stays exactly as-is.
            ("render", BuildRenderRoot),

            // `charter review <plan.charter.md> [--no-open]`: render the plan and serve it read-only over the loopback
            // review server for in-browser preview. Parsed with System.CommandLine, parallel to `render`; only
            // entered for the `review` verb so the banner / --version behavior above stays exactly as-is.
            ("review", BuildReviewRoot),

            // `charter export <plan.charter.md> -o <out.html>`: render the plan and, via Charter.Core.ArtifactExporter,
            // inline every local asset as a data: URI and scrub any remaining local path into one TRULY offline,
            // SDK-free HTML artifact, then write it. Parsed with System.CommandLine, parallel to `render`; only
            // entered for the `export` verb so the banner / --version behavior above stays exactly as-is.
            ("export", BuildExportRoot),

            // `charter headless <plan.charter.md> [--out-dir <dir>]`: the UNATTENDED path (Charter #7). Render the plan
            // to the same self-contained, SDK-free artifact `export` produces AND write the forensic record beside it —
            // the anchor->markdown-line source map plus the decisions and diagnostics that otherwise live only in the
            // review server's memory — at names derived from the plan's own file name, then exit. Starts no server, opens
            // no browser, waits on nothing. Exit 0 nothing outstanding, 2 a human must decide or fix something (both
            // files still written). Parsed with System.CommandLine, parallel to `render`; only entered for the `headless`
            // verb so the banner / --version behavior above stays exactly as-is.
            ("headless", BuildHeadlessRoot),

            // `charter handoff <plan.charter.md> -o <out.md> [--answers <answers.json>] [--fail-if-needs-human]`:
            // read the markdown and, via Charter.Core.HandoffMarkdown, convert every ::: directive block into plain
            // CommonMark Guardrails can consume — resolving each :::question against the optional --answers file (or
            // flagging it open when no answer is supplied) — then write the handoff markdown. THIS is the verb that
            // feeds Guardrails; `headless` above writes no CommonMark at all. With --fail-if-needs-human it also
            // evaluates Charter.Core.HandoffGate AFTER the write and returns HeadlessExitCodes.NeedsHuman when a
            // decision nobody made survived --answers (Charter #172). Parsed with System.CommandLine, parallel to
            // `render`; only entered for the `handoff` verb so the banner / --version behavior above stays as-is.
            ("handoff", BuildHandoffRoot),

            // `charter verify <handoff.md>`: recompute the chain-of-custody joins between a flattened plan and the
            // manifest `handoff --manifest` wrote beside it (Charter #192) -- the manifest's planSha256 against the
            // in-band plan stamp, its answersSha256 against the answers stamp, its handoffSha256 against the file as
            // it now stands, and its questions[] against the ids and Answered/Open states the document actually
            // carries. READ-ONLY: no writing, no network, no clock. Exit 0 every join holds and no escalation is
            // recorded, 2 a join disagreed or the manifest records gate.needsHuman, 1 it could not answer. It cannot
            // detect INCORRECTNESS -- both files are writable by the same party -- and its help says so at length.
            // Parsed with System.CommandLine, parallel to `render`; only entered for the `verify` verb so the banner
            // / --version behavior above stays exactly as-is.
            ("verify", BuildVerifyRoot),

            // `charter convert <input.md> -o <out.charter.md>`: the mechanical Markdown -> .charter.md SEED transform.
            // Via Charter.Core.MarkdownConvert, pass every existing block through unchanged and promote an allow-listed
            // "open questions" section's list items into open :::question blocks, then stamp the charter-format-version
            // marker via CharterFormat.EnsureVersionMarker so the seed is a valid, round-trippable .charter.md an agent
            // enriches. Deliberately NOT an LLM/rich generator (no :::diagram/:::comparison synthesis). Parsed with
            // System.CommandLine, parallel to `render`; only entered for the `convert` verb so the banner / --version
            // behavior above stays exactly as-is.
            ("convert", BuildConvertRoot),

            // `charter recap <range> -o <out.charter.md>`: the mechanical git-diff -> .charter.md SEED transform (Charter
            // #1) — `convert`'s mirror image, and the same contract. Via Charter.Core.DiffRecap, turn a range's diff into
            // an overview, a commit table and one per-line-annotatable :::diff per file, then stamp the marker via
            // CharterFormat.EnsureVersionMarker. Deliberately NOT a generator: the summary, the theme grouping, the
            // :::diagram and the questions a change raises all need judgment, so they are the authoring agent's job and
            // are named on stderr instead. Git is read ONLY (docs/plans/03 §5.1). Parsed with System.CommandLine, parallel
            // to `render`; only entered for the `recap` verb so the banner / --version behavior above stays exactly as-is.
            ("recap", BuildRecapRoot),

            // `charter skills install [--project] [--target <dir>] [--force]`: extract the skills bundled inside this
            // binary (skills/charter + skills/charter-format, embedded as resources) into Claude Code's skills directory
            // so `charter-format` becomes discoverable to Guardrails plan-breakdown. Parsed with System.CommandLine,
            // parallel to `render`; only entered for the `skills` verb so the banner / --version behavior stays as-is.
            ("skills", SkillsCommand.BuildRoot),

            // `charter sessions [--prune] [--stop-all]`: list the review servers running on this machine, sweep the
            // descriptors whose processes are gone, and stop the live ones (Charter #147). A HUMAN verb in a CLI that
            // is otherwise mostly an agent IPC — nothing listed running servers, so the only ways to find an abandoned
            // one were a failed `dotnet tool update` (the running binary holds its own file open) or a process-table
            // hunt. Parsed with System.CommandLine, parallel to `render`; only entered for the `sessions` verb so the
            // banner / --version behavior above stays exactly as-is.
            ("sessions", SessionsCommand.BuildRoot),

            // `charter poll [<plan.charter.md>] [--session <descriptor>] [--url <cap-url>] [--wait] [--apply]`: drain
            // queued review feedback (annotations + answers) from a running review server, closing the
            // author -> review -> handoff loop. Discovers the session via the per-user registry (or --session / --url),
            // proves it live, and writes one JSON envelope to stdout; with --apply it also writes the drained answers
            // INLINE into the plan's :::question blocks (the living-document write). Parsed with System.CommandLine,
            // parallel to `render`; only entered for the `poll` verb so the banner / --version behavior above stays as-is.
            ("poll", BuildPollRoot),

            // `charter resolve <plan.charter.md>`: the solo-review companion to `poll --apply` (§1.6). Apply a human
            // reviewer's queued answers INLINE into the plan's :::question blocks when no agent is looping `poll --apply`.
            // Prefers a live review server (peek -> apply -> commit), else reads the server-owned durable sidecar. The
            // inline write is single-writer-safe (duplicate-id refusal + concurrent-edit precondition, atomic in the plan
            // dir). Parsed with System.CommandLine, parallel to `render`; only entered for the `resolve` verb.
            ("resolve", BuildResolveRoot),

            // `charter reply <plan.charter.md> --to <comment-id> --body <text>`: the AGENT's voice in the review thread
            // (#106). Until now feedback was one-way — a reviewer commented, and the agent either revised the plan or did
            // not, which are indistinguishable from the browser. This appends a `reply` record to the agent's own author
            // log, so it can accept a comment, push back on it, or ask what was meant, WITHOUT touching the plan (the plan
            // stays single-writer) and without the server writing anything. A reviewer with the page open sees it arrive
            // over the review-log watch that already exists.
            ("reply", BuildReplyRoot),

            // `charter relay login <url> | status | logout`: attach this machine to a review relay the user operates
            // (Charter #279), so `charter review --relay` can make one review reachable from another device. Charter
            // ships with no relay address; until `login` has run, no verb makes an outbound connection.
            ("relay", RelayCommand.BuildRoot),
        };

    /// <summary>Every verb name, in dispatch order — what both help surfaces below enumerate.</summary>
    internal static IReadOnlyList<string> Names { get; } = Commands.Select(command => command.Name).ToArray();

    /// <summary>
    /// The plain-text command list appended to the unknown-verb error on STDERR. ASCII only, one line, and
    /// generated from <see cref="Names"/> so a typo'd verb is always answered with the REAL command set.
    /// </summary>
    internal static string CommandListLine =>
        $"Commands: {string.Join(", ", Names)}. Flags: --version, --help.";

    /// <summary>
    /// The banner's command list, as Spectre markup with every verb in green — generated from
    /// <see cref="Names"/>, which is what makes `charter --help` incapable of omitting a dispatchable verb.
    /// </summary>
    internal static string BannerCommandsLine =>
        "Status: the local review server is live. Commands: "
            + string.Join(", ", Names.Select(name => $"[green]{name}[/]"))
            + ".";

    // Wraps a verb's action body so an expected I/O / listener failure — IOException, UnauthorizedAccessException,
    // NotSupportedException, PathTooLongException, System.Net.HttpListenerException — or any other unexpected error
    // becomes ONE clean `charter <verb>: <message>` line on stderr + exit 1 (matching the "input plan not found"
    // one-liner style) rather than a raw unhandled stack trace. Example: `render -o <an existing directory>` now
    // prints `charter render: <message>` instead of dumping `Unhandled exception: System.UnauthorizedAccessException …`.
    private static int RunVerb(string verb, Func<int> body)
    {
        try
        {
            return body();
        }
        catch (Exception ex)
        {
            Console.Error.WriteLine($"charter {verb}: {ex.Message}");
            return 1;
        }
    }

    // Emit a NON-FATAL warning when a plan's charter-format-version marker is missing or unsupported, then let the
    // verb continue: a marker-less .charter.md still renders/reviews/exports/hands off, so this never changes an
    // exit code — it only surfaces the format-integrity gap on stderr (Charter #24). The range-enforcement against
    // an installed charter-format skill is the breakdown session's job, not the CLI's.
    private static void WarnOnVersionMarker(string verb, string markdown)
    {
        var result = CharterFormat.ValidateVersionMarker(markdown);
        if (result.Status != VersionMarkerStatus.Ok)
        {
            Console.Error.WriteLine($"charter {verb}: warning: {result.Message}");
        }
    }

    // Emit a NON-FATAL warning when a plan carries two or more :::question blocks sharing an id, then let the verb
    // continue. charter-format calls a duplicate question id a REVIEW-TIME error, but the only enforcement used to
    // live in QuestionResolution's answer-drain — so `render`, `review` and `handoff` passed duplicates through
    // silently and the human answered first and failed afterwards (Charter #48/C6). This surfaces it at the front of
    // the loop (review STARTS with render) WITHOUT changing an exit code: a plan that otherwise renders still
    // renders, matching the version-marker warning idiom above. Best-effort — a lint failure must never break a verb.
    private static void WarnOnDuplicateQuestionIds(string verb, string markdown)
    {
        IReadOnlyList<string> duplicates;
        try
        {
            duplicates = QuestionResolution.FindDuplicateQuestionIds(markdown);
        }
        catch (Exception)
        {
            return;
        }

        if (duplicates.Count == 0)
        {
            return;
        }

        // ASCII only, so the message is byte-stable across the Win/macOS/Linux console encodings CI runs on
        // (the same rule `charter convert`'s promotion report follows).
        Console.Error.WriteLine(
            $"charter {verb}: warning: duplicate :::question id(s): {string.Join(", ", duplicates)}. "
                + "Question ids must be document-unique -- an answer would resolve into every block sharing an id, "
                + "and `charter poll --apply` / `charter resolve` will refuse the write.");
    }

    // The missing-lean lint (Charter #142). An omitted optional field produces valid output, so nothing in the
    // pipeline ever objected — eleven questions were authored across two real plans without a `recommended` and
    // the omission surfaced only when a human noticed the absent "(Recommended)" tags in the review panel.
    // This turns an invisible omission into a visible one at the moment of authoring, which is the only moment
    // it is cheap to fix.
    //
    // A WARNING, never an error: some forks genuinely are 50/50, and the deliberate `"recommended": null`
    // opt-out is already excluded by the lint itself.
    private static void WarnOnMissingRecommendation(string verb, string markdown)
    {
        IReadOnlyList<string> missing;
        try
        {
            missing = QuestionResolution.FindQuestionsMissingRecommendation(markdown);
        }
        catch (Exception)
        {
            return;
        }

        if (missing.Count == 0)
        {
            return;
        }

        // ASCII only, so the message is byte-stable across the Win/macOS/Linux console encodings CI runs on.
        Console.Error.WriteLine(
            $"charter {verb}: warning: {missing.Count} open question(s) carry no `recommended`: "
                + $"{string.Join(", ", missing)}. "
                + "`charter headless` escalates an open human question, and without a lean that escalation says "
                + "a human must decide while offering nothing to decide with. Add `recommended` (verbatim one of "
                + "the options), or write `\"recommended\": null` to record that you considered a lean and "
                + "declined -- an ABSENT key is indistinguishable from never having known the field exists.");
    }

    // An optional `:::question` field of the wrong JSON type is dropped by the parser and the question renders as an
    // ordinary form, so nothing on the page says anything is missing (Charter #245). Warned, never refused, matching
    // the `recommended` precedent above: an optional field should not block a review, but it must not be silent.
    // One line per dropped field, each naming the question, its line and what the reader loses.
    private static void WarnOnWrongTypedFields(string verb, string markdown)
    {
        IReadOnlyList<WrongTypedQuestionField> dropped;
        try
        {
            dropped = QuestionResolution.FindWrongTypedOptionalFields(markdown);
        }
        catch (Exception)
        {
            return;
        }

        // ASCII only, so the message is byte-stable across the Win/macOS/Linux console encodings CI runs on.
        foreach (var field in dropped)
        {
            Console.Error.WriteLine(
                $"charter {verb}: warning: question '{field.QuestionId}' (line {field.SourceLine}): "
                    + $"`{field.Field}` must be a string, got {field.ActualType} -- it was dropped: "
                    + field.Consequence);
        }
    }

    // The untracked-deferral lint (Charter #156). A deferral written in prose has no owner and no expiry:
    // the plan is handed off, executed and archived, and the deferred item survives only as a sentence in a
    // document nobody re-reads. On the page "deferred to #228, which is open" and "deferred into the void"
    // look identical, so a reviewer has to think to interrogate the silence. One did, which is why this
    // exists — the same shape as the `recommended` warning: make the omission visible while authoring.
    //
    // Charter checks the CONVENTION only — that something is named. Whether that issue exists, is open, or
    // is even about the right thing is a network lookup against one vendor's tracker, and it stays with the
    // agent, which already has the tooling and already knows the project. That keeps the binary offline and
    // makes the convention work for GitLab, Jira or a text file just as well as GitHub.
    private static void WarnOnUntrackedDeferrals(string verb, string markdown)
    {
        IReadOnlyList<UntrackedDeferral> deferrals;
        try
        {
            deferrals = DeferralLint.Find(markdown);
        }
        catch (Exception)
        {
            return;
        }

        if (deferrals.Count == 0)
        {
            return;
        }

        // ASCII only, so the message is byte-stable across the Win/macOS/Linux console encodings CI runs on.
        Console.Error.WriteLine(
            $"charter {verb}: warning: {deferrals.Count} deferral(s) name nothing that tracks them:");
        foreach (var deferral in deferrals)
        {
            Console.Error.WriteLine($"  line {deferral.SourceLine}: {deferral.Excerpt}");
        }

        Console.Error.WriteLine(
            "  Cite the issue that tracks each one (`#123`, or a ticket URL). If nothing tracks it yet, that "
                + "is the decision to put in front of the reviewer -- file it, or ask them in a :::question.");
    }

    // The local-link lint (Charter #273). `charter review` serves the plan's directory and below, nothing else,
    // so a link that climbs above it, a root-absolute path, a file: URL or a missing file cannot open from the
    // review page. Before this the click landed on a blank tab with no hint why. A warning only: the link is
    // still right on GitHub, in an editor and in the handoff.
    private static void WarnOnUnservableLinks(string verb, string markdown, string planPath)
    {
        IReadOnlyList<UnservableLink> links;
        try
        {
            links = LocalLinkLint.Find(markdown, Path.GetDirectoryName(Path.GetFullPath(planPath)) ?? ".");
        }
        catch (Exception)
        {
            return;
        }

        if (links.Count == 0)
        {
            return;
        }

        // ASCII only, so the message is byte-stable across the Win/macOS/Linux console encodings CI runs on.
        Console.Error.WriteLine(
            $"charter {verb}: warning: {links.Count} local link(s) will not open from the review page:");
        foreach (var link in links)
        {
            Console.Error.WriteLine($"  line {link.SourceLine}: {link.Target} -- {link.Reason}");
        }

        Console.Error.WriteLine(
            "  The review server serves only the plan's directory and below. Link a file there, or write the "
                + "path as inline code (`docs/decisions/0002-foo.md`).");
    }

    // The nested-directive lint (Charter #203): a ::: container that the RENDERER draws live but the BLOCK
    // MODEL cannot see, because BlockDocument.Parse yields top-level nodes only. The reviewer is shown a real
    // :::question form; needsHuman reads false, the flatten emits its raw JSON body as prose, and no answer to
    // it can ever be folded back. Warned at author time — on `render`, `review` and `handoff`, exactly where
    // its siblings warn — because by the time the divergence bites, the reviewer has already answered.
    //
    // `charter export` deliberately does not warn, matching the existing pattern: export is the offline
    // artifact write, not an authoring or hand-off step.
    private static void WarnOnNestedDirectives(string verb, string markdown)
    {
        IReadOnlyList<NestedDirective> nested;
        try
        {
            // try/caught like its siblings: `render` must survive input the parse kernels throw on, and this
            // one walks deeper into the tree than any of them.
            nested = NestedDirectiveLint.Find(markdown);
        }
        catch (Exception)
        {
            return;
        }

        if (nested.Count == 0)
        {
            return;
        }

        // ASCII only, so the message is byte-stable across the Win/macOS/Linux console encodings CI runs on.
        Console.Error.WriteLine(
            $"charter {verb}: warning: {nested.Count} ::: directive(s) are nested inside a container that "
                + "renders its children, so they are drawn on the page but are not blocks:");
        foreach (var directive in nested)
        {
            Console.Error.WriteLine(
                $"  line {directive.SourceLine}: :::{directive.Directive}{NestedConsequence(directive.Kind)}");
        }

        Console.Error.WriteLine(
            "  A ::: directive must be a top-level block. Move each one out of its container (prose above or "
                + "below the callout reads the same), or drop the directive and write its body as prose.");
    }

    // What each nested kind actually costs, so the warning ranks itself rather than making a reviewer rank it.
    // The wording follows the tiers PlanInventory and HandoffGate act on, read out of the real flatten.
    private static string NestedConsequence(BlockKind kind) => kind switch
    {
        BlockKind.Question =>
            " -- DECISION LOST: it renders as an answerable form, but no answer to it can be folded back and "
                + "the record cannot report it (needs-human).",
        BlockKind.Diff =>
            " -- CONTENT CORRUPTED: it flattens as blockquoted prose, where line-initial + and - are read as "
                + "bullet markers, so added and removed lines become indistinguishable.",
        BlockKind.Unknown =>
            " -- UNKNOWABLE: an unrecognized directive here may be a misspelled :::question hiding a decision.",
        _ => " -- it flattens as blockquoted prose, losing the block's framing and its anchors.",
    };

    // Builds the root command hosting the `render` subcommand wired to Charter.Core.CharterRenderer.
    private static RootCommand BuildRenderRoot()
    {
        var inputArgument = new Argument<string>("input")
        {
            Description = "Path to the Charter plan (.charter.md) to render.",
        };
        var outOption = new Option<string>("--out", "-o")
        {
            Description = "Path to write the rendered HTML artifact.",
            Required = true,
        };

        var render = new Command("render", "Render a Charter plan (.charter.md) to one portable HTML file.")
        {
            inputArgument,
            outOption,
        };

        render.SetAction(parseResult => RunVerb("render", () =>
        {
            string inputPath = parseResult.GetValue(inputArgument)!;
            string outputPath = parseResult.GetValue(outOption)!;

            if (!File.Exists(inputPath))
            {
                Console.Error.WriteLine($"charter render: input plan not found: {inputPath}");
                return 1;
            }

            string markdown = File.ReadAllText(inputPath);
            WarnOnVersionMarker("render", markdown);
            WarnOnDuplicateQuestionIds("render", markdown);
            WarnOnMissingRecommendation("render", markdown);
            WarnOnWrongTypedFields("render", markdown);
            WarnOnUntrackedDeferrals("render", markdown);
            WarnOnNestedDirectives("render", markdown);
            WarnOnUnservableLinks("render", markdown, inputPath);
            string html = CharterRenderer.Render(markdown);

            string? outputDir = Path.GetDirectoryName(Path.GetFullPath(outputPath));
            if (!string.IsNullOrEmpty(outputDir))
            {
                Directory.CreateDirectory(outputDir);
            }

            File.WriteAllText(outputPath, html);
            Console.WriteLine($"Rendered {inputPath} -> {outputPath}");
            return 0;
        }));

        return new RootCommand("Charter — visual, reviewable plans your agent drafts, annotated in place.")
        {
            render,
        };
    }

    // Builds the root command hosting the `export` subcommand wired to Charter.Core.ArtifactExporter.
    private static RootCommand BuildExportRoot()
    {
        var inputArgument = new Argument<string>("input")
        {
            Description = "Path to the Charter plan (.charter.md) to export.",
        };
        var outOption = new Option<string>("--out", "-o")
        {
            Description = "Path to write the self-contained, offline HTML artifact.",
            Required = true,
        };

        var export = new Command("export", "Export a Charter plan (.charter.md) to one self-contained, offline HTML file.")
        {
            inputArgument,
            outOption,
        };

        export.SetAction(parseResult => RunVerb("export", () =>
        {
            string inputPath = parseResult.GetValue(inputArgument)!;
            string outputPath = parseResult.GetValue(outOption)!;

            if (!File.Exists(inputPath))
            {
                Console.Error.WriteLine($"charter export: input plan not found: {inputPath}");
                return 1;
            }

            string markdown = File.ReadAllText(inputPath);
            WarnOnVersionMarker("export", markdown);

            // The plan's own directory is the confinement root ArtifactExporter uses to resolve and inline the
            // plan's local asset references; reads never escape it.
            string planDirectory = Path.GetDirectoryName(Path.GetFullPath(inputPath))!;
            string html = ArtifactExporter.Export(markdown, planDirectory);

            string? outputDir = Path.GetDirectoryName(Path.GetFullPath(outputPath));
            if (!string.IsNullOrEmpty(outputDir))
            {
                Directory.CreateDirectory(outputDir);
            }

            File.WriteAllText(outputPath, html);
            Console.WriteLine($"Exported {inputPath} -> {outputPath}");
            return 0;
        }));

        return new RootCommand("Charter — visual, reviewable plans your agent drafts, annotated in place.")
        {
            export,
        };
    }

    // Builds the root command hosting the `headless` subcommand wired to Charter.Cli.HeadlessCommand (which
    // composes Charter.Core's ArtifactExporter and HeadlessRecord). No --out option: BOTH output names are derived
    // from the plan's own file name, which is the point — a collecting harness computes them from the plan path
    // with nothing passed and nothing configured. --out-dir only relocates the pair.
    private static RootCommand BuildHeadlessRoot()
    {
        var inputArgument = new Argument<string>("input")
        {
            Description = "Path to the Charter plan (.charter.md) to render and record.",
        };
        var outDirOption = new Option<string?>("--out-dir")
        {
            Description =
                "Directory to write <plan-stem>.html and <plan-stem>.headless.json into. Defaults to the plan's "
                + "own directory. Created if missing; the file names never change.",
        };

        var headless = new Command(
            "headless",
            "Render a Charter plan for an UNATTENDED run: the self-contained artifact plus a forensic record "
                + "(anchor->line source map, open decisions, diagnostics) at paths derived from the plan's name. "
                + "Starts no server and never waits for a human. Exit 0 nothing outstanding, 2 a human must decide "
                + "or fix something (both files are still written).")
        {
            inputArgument,
            outDirOption,
        };

        headless.SetAction(parseResult => RunVerb("headless", () =>
        {
            string inputPath = parseResult.GetValue(inputArgument)!;
            string? outDirectory = parseResult.GetValue(outDirOption);

            return HeadlessCommand.Execute(inputPath, outDirectory);
        }));

        return new RootCommand("Charter — visual, reviewable plans your agent drafts, annotated in place.")
        {
            headless,
        };
    }

    // Builds the root command hosting the `handoff` subcommand wired to Charter.Core.HandoffMarkdown.
    private static RootCommand BuildHandoffRoot()
    {
        var inputArgument = new Argument<string>("input")
        {
            Description = "Path to the Charter plan (.charter.md) to hand off.",
        };
        var outOption = new Option<string>("--out", "-o")
        {
            Description = "Path to write the plain-CommonMark handoff markdown.",
            Required = true,
        };
        var answersOption = new Option<string?>("--answers")
        {
            Description =
                "Optional path to a JSON file mapping question id -> answer value(s), resolving open questions. "
                + "An entry is REJECTED -- exit 1, NOTHING written, every violation named on stderr -- when its "
                + "value is not one of a select question's `options`, is the wrong count for the question's "
                + "`mode`, is empty/null (omit the id instead; an empty value is not a way to un-answer a "
                + "question) or blank, carries a CONTROL character (U+000A is the only line break an answer may "
                + "hold -- a bare CR or a form feed would put a line terminator into the handed-off CommonMark), "
                + "or would REPLACE a decision the plan already records inline. It may fill "
                + "an unanswered question and may re-state a recorded answer verbatim; it may not overwrite one.",
        };
        var failIfNeedsHumanOption = new Option<bool>("--fail-if-needs-human")
        {
            Description =
                "Exit " + HeadlessExitCodes.NeedsHuman + " when the plan still needs a human AFTER --answers is "
                + "merged. The handoff IS STILL WRITTEN -- this is an escalation, not a refusal. Blocks on: an "
                + "unanswered `target: human` question; an unanswered `target: agent` question carrying neither "
                + "`options` nor `recommended` (nothing to decide it with); a :::question body that will not "
                + "parse; an unrecognized ::: directive (a misspelled :::questoin hides its target there); and "
                + "duplicate question ids. Each is named on stderr with its id, title and target, along with any "
                + "--answers id that matched no question in the plan. Default behaviour is unchanged. It does "
                + "NOT imply --manifest: a gate flag must not write an unbidden file.",
        };
        var manifestOption = new Option<bool>("--manifest")
        {
            Description =
                "Also write a chain-of-custody manifest describing THIS resolution: which plan, which answers, "
                + "which output, the sha256 of all three, every question's resolved answer and whether it came "
                + "from the plan (`inline`) or the file (`answers-file`), and the gate's verdict. It is a "
                + "BOOLEAN, not a path -- the name is derived from --out (`-o plan.md` => `plan.manifest.json`) "
                + "so a harness computes it without being told, and a derived name colliding with the plan or "
                + "with --out is refused. It does NOT imply --fail-if-needs-human: asking for a file must not "
                + "change an exit code. The gate is evaluated either way; `gate.flagPassed` records which.",
        };

        var handoff = new Command(
            "handoff",
            "Convert a reviewed Charter plan (.charter.md) to plain-CommonMark handoff markdown for Guardrails. "
                + "Exit codes: 0 the handoff was written and nothing is outstanding; "
                + HeadlessExitCodes.NeedsHuman + " (only with --fail-if-needs-human) the handoff WAS STILL "
                + "WRITTEN and something needs a human -- read stderr, then the file; 1 a verb error (plan not "
                + "found, unreadable --answers, an --answers entry REJECTED against its question's mode, options "
                + "or already-recorded answer, or a --manifest name that would collide with the plan or with "
                + "--out). A 1 means the INVOCATION failed, not that the disk is untouched: every check above "
                + "runs before the write, so nothing was written -- but the handoff is written BEFORE its "
                + "manifest, so a --manifest run that fails at the second write leaves a valid handoff with no "
                + "manifest. That order is deliberate: a handoff with no manifest is an honest degraded state, "
                + "while a manifest describing a file that does not exist is a lie. "
                + ExitCodeVocabularyNote)
        {
            inputArgument,
            outOption,
            answersOption,
            failIfNeedsHumanOption,
            manifestOption,
        };

        handoff.SetAction(parseResult => RunVerb("handoff", () =>
        {
            string inputPath = parseResult.GetValue(inputArgument)!;
            string outputPath = parseResult.GetValue(outOption)!;
            string? answersPath = parseResult.GetValue(answersOption);
            bool failIfNeedsHuman = parseResult.GetValue(failIfNeedsHumanOption);
            bool writeManifest = parseResult.GetValue(manifestOption);

            if (!File.Exists(inputPath))
            {
                Console.Error.WriteLine($"charter handoff: input plan not found: {inputPath}");
                return 1;
            }

            // Derived from --out, never named (Charter #187). `charter headless` exists partly to give a
            // harness "a path convention it can compute from the plan path alone", and a --manifest that took
            // a path would be the opposite: another thing to tell the harness. Refused rather than written
            // when the derived name would land on the plan or on the handoff itself -- the derived-name
            // convention's one sharp edge, refused the same way HeadlessCommand refuses its own.
            string? manifestPath = writeManifest ? DeriveManifestPath(outputPath) : null;
            if (manifestPath is not null
                && ReportManifestNameCollision(manifestPath, inputPath, outputPath) is { } collision)
            {
                return collision;
            }

            // --answers is OPTIONAL: when omitted, answers stays null and every :::question is handed off as an
            // open/unresolved question (a legitimate, common case). When supplied, the file is read ONCE into
            // its values plus the hash of the exact text they were parsed from -- the pair the in-band answers
            // stamp and the manifest's `answersSha256` both come from.
            HandoffAnswers? answers = null;
            if (!string.IsNullOrEmpty(answersPath))
            {
                if (!File.Exists(answersPath))
                {
                    Console.Error.WriteLine($"charter handoff: answers file not found: {answersPath}");
                    return 1;
                }

                try
                {
                    answers = ReadAnswers(answersPath);
                }
                catch (JsonException ex)
                {
                    Console.Error.WriteLine($"charter handoff: could not parse answers JSON: {ex.Message}");
                    return 1;
                }
            }

            string markdown = File.ReadAllText(inputPath);
            WarnOnVersionMarker("handoff", markdown);
            WarnOnDuplicateQuestionIds("handoff", markdown);
            WarnOnMissingRecommendation("handoff", markdown);
            WarnOnWrongTypedFields("handoff", markdown);
            WarnOnUntrackedDeferrals("handoff", markdown);
            WarnOnNestedDirectives("handoff", markdown);
            WarnOnUnservableLinks("handoff", markdown, inputPath);

            // BEFORE the write, never after (Charter #186). An --answers entry naming a value this plan's own
            // schema forbids is not a plan defect, it is a bad INVOCATION -- the same class as the unparseable
            // answers file above, which has always exited 1 with nothing written; drawing the line at "is it
            // syntactically JSON" would be arbitrary. It is deliberately NOT the escalation code: every exit 2
            // in this pipeline means "the output exists, go read it", and writing a handoff here would produce
            // a plan.md that silently differs from the resolution the caller asked for, with the difference
            // living only on stderr -- the out-of-band-signalling failure the in-band stamp exists to fight.
            var rejected = AnswerRules.CheckAll(markdown, answers?.Values);
            if (rejected.Count > 0)
            {
                return ReportRejectedAnswers(rejected, answersPath!);
            }

            string handoffMarkdown = HandoffMarkdown.Emit(markdown, answers?.Values, answers?.Sha256);

            // AT MOST ONE Evaluate per invocation, and it feeds BOTH consumers (Charter #187). It used to live
            // inside the --fail-if-needs-human branch; the manifest needs the same verdict AND the same
            // per-question resolution, and a second Evaluate would be a second resolution of the same plan --
            // the one thing a chain-of-custody artifact must never be assembled from. Evaluated here, BEFORE
            // the write, so the manifest can be built from a value rather than from a re-run.
            HandoffGateResult? gate = failIfNeedsHuman || writeManifest
                ? HandoffGate.Evaluate(markdown, answers?.Values)
                : null;

            string? outputDir = Path.GetDirectoryName(Path.GetFullPath(outputPath));
            if (!string.IsNullOrEmpty(outputDir))
            {
                Directory.CreateDirectory(outputDir);
            }

            // HANDOFF FIRST, THEN MANIFEST. A handoff with no manifest is an honest degraded state a caller can
            // see and re-run; a manifest describing a file that does not exist is a lie, and it is the exact
            // lie this artifact was built to make impossible.
            WriteAtomic(outputPath, handoffMarkdown);
            Console.WriteLine($"Handed off {inputPath} -> {outputPath}");

            if (manifestPath is not null)
            {
                WriteAtomic(
                    manifestPath,
                    HandoffManifest.Build(
                        markdown,
                        handoffMarkdown,
                        answers,
                        gate!,
                        failIfNeedsHuman,
                        new HandoffManifestFiles(
                            Path.GetFileName(Path.GetFullPath(inputPath)),
                            answersPath is null ? null : Path.GetFileName(Path.GetFullPath(answersPath)),
                            Path.GetFileName(Path.GetFullPath(outputPath))),
                        CharterVersion.Current).ToJson());
                Console.WriteLine($"Manifest {inputPath} -> {manifestPath}");
            }

            if (!failIfNeedsHuman)
            {
                return 0;
            }

            // The gate's VERDICT is reported after the write, never instead of it (Charter #172). Every exit 2
            // in this pipeline means "the output exists, go read it" -- `charter headless`'s, Guardrails'
            // BreakdownCommand's, and Guardrails' ExitCodes.TaskFailed's -- and inverting that here would be
            // the exact class of seam-level surprise the flag exists to prevent. Refusing to write also would
            // not WORK: the write above is unconditional, so a refusal leaves the PREVIOUS run's plan.md in
            // place, and a stale flattened plan carries no open-question markers at all -- internally
            // consistent, passing any lint, and indistinguishable to a consumer that only checks the extension.
            return ReportHandoffGate(gate!, outputPath);
        }));

        return new RootCommand("Charter — visual, reviewable plans your agent drafts, annotated in place.")
        {
            handoff,
        };
    }

    // Builds the root command hosting the `verify` subcommand wired to VerifyCommand (Charter #192).
    private static RootCommand BuildVerifyRoot()
    {
        var inputArgument = new Argument<string>("handoff")
        {
            Description =
                "Path to the flattened CommonMark `charter handoff -o` wrote. The manifest is FOUND from it, "
                    + "by replacing the final extension with `.manifest.json` -- pass the handoff, not the "
                    + "manifest, and not the .charter.md plan.",
        };

        var verify = new Command(
            "verify",
            "Recompute the chain-of-custody joins between a flattened plan and the manifest beside it. "
                + "READ-ONLY: writes nothing, opens no network connection, reads no clock. Checks the "
                + "manifest's planSha256 against the handoff's in-band plan stamp, its answersSha256 against "
                + "the answers stamp, its handoffSha256 against this file as it now stands, and its "
                + "questions[] against the ids and Answered/Open states the document actually carries. "
                + "Exit codes: 0 every join holds and the manifest records no outstanding escalation; "
                + HeadlessExitCodes.NeedsHuman + " a join disagreed OR the manifest records "
                + "gate.needsHuman -- read stderr; 1 verify could not answer (handoff unreadable, no manifest "
                + "beside it, unparseable manifest, a schema this build does not know, or no in-band stamp) "
                + "-- a 1 is NOT a verdict. "
                + VerifyCommand.NotProvenNote + " "
                + "It also cannot find a manifest that was left behind: discovery is co-location plus "
                + "co-naming, so a handoff copied elsewhere without its manifest returns 1 forever, which is "
                + "a fact about where the file is and not evidence about the run. "
                + "NOT THIS VERB: the review-side checks (a stale plan, uncommitted comments) are `charter "
                + "review verify`, which is not built yet. "
                + ExitCodeVocabularyNote)
        {
            inputArgument,
        };

        verify.SetAction(parseResult => RunVerb(
            "verify", () => VerifyCommand.Execute(parseResult.GetValue(inputArgument)!)));

        return new RootCommand("Charter — visual, reviewable plans your agent drafts, annotated in place.")
        {
            verify,
        };
    }

    /// <summary>
    /// The one sentence every verb whose help mentions an exit <c>2</c> appends, so a pipeline author reading
    /// ANY of them meets the same warning. Charter #173 asked for the opposite note — it assumed Charter's 2
    /// and Guardrails' 2 disagree — but reading Guardrails' source settles it the other way: its
    /// <c>BreakdownCommand.NotCleanExitCode</c> ("a 2 means READ THE FOLDER") and its
    /// <c>ExitCodes.TaskFailed</c> ("the run completed but at least one task needs a human") share exactly
    /// this post-condition. The outlier is Charter's own drain vocabulary.
    /// ASCII only, so the line is byte-stable across the Win/macOS/Linux console encodings CI runs on.
    /// </summary>
    internal const string ExitCodeVocabularyNote =
        "NOTE ON 2: a 2 here means the same thing it means in `charter headless` and in Guardrails -- the "
        + "output exists, go read it. The OUTLIER is Charter's own `poll`/`resolve` 2, which means a queue was "
        + "found and it was empty. Do not read one vocabulary as the other.";

    /// <summary>
    /// The manifest's derived path: <c>--out</c> with its final extension replaced by
    /// <c>.manifest.json</c> (Charter #187). <c>-o plan.md</c> ⇒ <c>plan.manifest.json</c>;
    /// <c>-o ../gr/plan.md</c> ⇒ <c>../gr/plan.manifest.json</c>, so the manifest always lands beside the
    /// handoff it describes.
    /// </summary>
    /// <remarks>
    /// <b>This is now a CONTRACT, not a convention</b> (Charter #192). It used to be an implementation detail
    /// of one flag — nothing but <c>handoff</c> ever computed the name, so changing it would only have changed
    /// where a file landed. <c>charter verify</c> uses the same function to FIND that file from the handoff
    /// alone, so the derivation is the discovery rule: change it and every already-written pair stops being
    /// discoverable. One function, shared, for the same reason <see cref="HeadlessCommand.SamePath"/> is —
    /// a second copy is a second chance for the two ends to disagree.
    /// </remarks>
    internal static string DeriveManifestPath(string outputPath)
    {
        string full = Path.GetFullPath(outputPath);
        return Path.Combine(
            Path.GetDirectoryName(full)!, Path.GetFileNameWithoutExtension(full) + ".manifest.json");
    }

    /// <summary>
    /// Refuse a derived manifest name that would land on the plan or on the handoff, returning the verb-error
    /// code — or null when the name is free.
    /// </summary>
    /// <remarks>
    /// <para>
    /// <b>The plan collision is real:</b> a plan named <c>x.manifest.json</c> beside <c>-o x.md</c> derives
    /// straight onto the SOURCE. Charter never overwrites its own input, so the derived-name convention's sharp
    /// edge is refused rather than papered over — the same call <c>HeadlessCommand</c> makes about its own two
    /// derived names.
    /// </para>
    /// <para>
    /// <b>The handoff collision is currently UNREACHABLE, and the check is the tripwire that keeps it so.</b>
    /// <c>-o plan.manifest.json</c> looks like it must derive onto itself and does not: the stem is
    /// <c>plan.manifest</c>, so the manifest lands at <c>plan.manifest.manifest.json</c>. Ugly, harmless, and
    /// asserted from outside by <c>TheDerivedNameIsNeverTheHandoffItself_ForAnyOutShape</c> — which is where a
    /// future change to <see cref="DeriveManifestPath"/> that DID collide would be caught. The branch is kept
    /// because it costs one comparison and states the invariant at the seam that would violate it.
    /// </para>
    /// </remarks>
    private static int? ReportManifestNameCollision(string manifestPath, string inputPath, string outputPath)
    {
        if (HeadlessCommand.SamePath(manifestPath, inputPath))
        {
            Console.Error.WriteLine(
                $"charter handoff: the derived --manifest path would overwrite the plan itself ({inputPath}). "
                    + "Rename the plan (the convention is <name>.charter.md) or choose a different --out.");
            return 1;
        }

        if (HeadlessCommand.SamePath(manifestPath, outputPath))
        {
            Console.Error.WriteLine(
                $"charter handoff: the derived --manifest path would overwrite the handoff itself "
                    + $"({outputPath}). The manifest is named from --out by replacing its extension, so an "
                    + "--out already ending in `.manifest.json` collides with itself. Choose a different --out.");
            return 1;
        }

        return null;
    }

    /// <summary>
    /// Write <paramref name="contents"/> to <paramref name="path"/> via a sibling temp file and one
    /// <c>File.Move(overwrite: true)</c>, so the file is never observed half-written.
    /// </summary>
    /// <remarks>
    /// It matters most for the pair this verb now writes: a reader that catches a truncated handoff, or a
    /// truncated manifest, gets a document that PARSES and is wrong rather than one that fails loudly. The temp
    /// file is a sibling so the move stays within one volume (a cross-volume <c>File.Move</c> degrades to a
    /// copy, which is not atomic), and it is removed on any failure so a crashed run leaves no litter beside
    /// the caller's output.
    /// </remarks>
    private static void WriteAtomic(string path, string contents)
    {
        string full = Path.GetFullPath(path);
        string temp = full + ".charter-tmp-" + Guid.NewGuid().ToString("N");

        try
        {
            File.WriteAllText(temp, contents);
            File.Move(temp, full, overwrite: true);
        }
        catch (Exception)
        {
            try
            {
                File.Delete(temp);
            }
            catch (Exception)
            {
                // Best-effort cleanup; the original failure is what the caller must see.
            }

            throw;
        }
    }

    /// <summary>
    /// Name every rejected <c>--answers</c> entry on STDERR and return the verb-error code (Charter #186).
    /// EVERY violation is listed, never just the first: a pipeline fixing an answers file one exit code at a
    /// time is a pipeline running many times to learn what it could have learned once. ASCII only, for the
    /// same reason as the gate's report.
    /// </summary>
    /// <remarks>
    /// The residual hazard is stated rather than hidden: refusing to write leaves a PREVIOUS run's handoff in
    /// place, and the in-band <c>plan-sha256</c> stamp cannot expose it (same plan, different answers file).
    /// Closing that needs a hash of the ANSWERS beside it, which is Charter #187's manifest, not this.
    /// </remarks>
    private static int ReportRejectedAnswers(IReadOnlyList<AnswerRejection> rejected, string answersPath)
    {
        string entries = rejected.Count == 1 ? "entry" : "entries";
        Console.Error.WriteLine(
            $"charter handoff: {rejected.Count} --answers {entries} REJECTED -- exit 1. NOTHING was written. "
                + "An answers file may FILL an unanswered :::question and may re-state a recorded answer "
                + "verbatim; it may never replace one, and an empty value is not a way to un-answer a "
                + $"question. Fix {answersPath}, or record the decision inline in the plan and drop the id.");

        foreach (AnswerRejection rejection in rejected)
        {
            string where = rejection.SourceLine is { } line ? $" (line {line})" : string.Empty;
            Console.Error.WriteLine($"  rejected-answer '{rejection.QuestionId}'{where} -- {rejection.Reason}");
        }

        return 1;
    }

    /// <summary>
    /// Name every blocking item on STDERR (stdout keeps its single written-file line) and return the
    /// escalation code, or 0 when nothing blocks. Same shape as <c>charter headless</c>'s escalation report,
    /// and ASCII only for the same reason.
    /// </summary>
    private static int ReportHandoffGate(HandoffGateResult gate, string outputPath)
    {
        // Reported whether or not anything BLOCKS, and deliberately not itself a blocker. An id the plan does
        // not carry means a stale id, a renamed question, or a generator written against a different plan --
        // all of which Charter used to discard in silence, so "your answers file had 3 ids and none matched"
        // was unobservable. It does not change the exit code because the questions it failed to answer already
        // do, and inventing a second veto here would be a rule nothing else in the pipeline shares.
        if (gate.UnmatchedAnswerIds.Count > 0)
        {
            Console.Error.WriteLine(
                $"charter handoff: warning: {gate.UnmatchedAnswerIds.Count} --answers id(s) matched no "
                    + $":::question in the plan and were discarded: {string.Join(", ", gate.UnmatchedAnswerIds)}.");
        }

        if (!gate.NeedsHuman)
        {
            return 0;
        }

        Console.Error.WriteLine(
            $"charter handoff: {gate.Blockers.Count} item(s) need a human -- exit "
                + $"{HeadlessExitCodes.NeedsHuman}. The handoff WAS written to {outputPath}; this is an "
                + "escalation, not a failure. Settle these in the .charter.md (or in --answers) and re-run.");

        foreach (HandoffBlocker blocker in gate.Blockers)
        {
            string where = blocker.SourceLine is { } line ? $" (line {line})" : string.Empty;
            string who = blocker.Id is { Length: > 0 } id ? $" '{id}'" : string.Empty;
            string target = blocker.Target is { Length: > 0 } value ? $" [target: {value}]" : string.Empty;
            string title = blocker.Title is { Length: > 0 } text ? $": {text}" : string.Empty;

            Console.Error.WriteLine($"  {blocker.Kind}{who}{where}{target}{title} -- {blocker.Detail}");
        }

        return HeadlessExitCodes.NeedsHuman;
    }

    // Builds the root command hosting the `convert` subcommand wired to Charter.Core.MarkdownConvert.
    private static RootCommand BuildConvertRoot()
    {
        var inputArgument = new Argument<string>("input")
        {
            Description = "Path to the plain Markdown document (.md) to convert into a .charter.md seed.",
        };
        var outOption = new Option<string>("--out", "-o")
        {
            Description = "Path to write the .charter.md seed.",
            Required = true,
        };

        var convert = new Command("convert", "Convert a plain Markdown document into a valid .charter.md seed (best-effort; an agent then enriches it).")
        {
            inputArgument,
            outOption,
        };

        convert.SetAction(parseResult => RunVerb("convert", () =>
        {
            string inputPath = parseResult.GetValue(inputArgument)!;
            string outputPath = parseResult.GetValue(outOption)!;

            if (!File.Exists(inputPath))
            {
                Console.Error.WriteLine($"charter convert: input document not found: {inputPath}");
                return 1;
            }

            // Convert does the block pass-through + open-questions heuristic; EnsureVersionMarker (slice 3, the SSOT
            // for the frontmatter marker) stamps charter-format-version so the seed is a valid, round-trippable
            // .charter.md. No version-marker warning here: a plain .md is expected to be marker-less, and convert's
            // whole job is to add the marker.
            string markdown = File.ReadAllText(inputPath);
            ConvertResult conversion = MarkdownConvert.Convert(markdown);
            string seed = CharterFormat.EnsureVersionMarker(conversion.Markdown);

            string? outputDir = Path.GetDirectoryName(Path.GetFullPath(outputPath));
            if (!string.IsNullOrEmpty(outputDir))
            {
                Directory.CreateDirectory(outputDir);
            }

            File.WriteAllText(outputPath, seed);
            Console.WriteLine($"Converted {inputPath} -> {outputPath}");

            // Surface the promotion report on stderr (never stdout, never the exit code): one summary per promoted
            // section, plus a warning naming any complex/nested item left as prose so it is never silently dropped
            // (Charter #34).
            ReportConversion(conversion);
            return 0;
        }));

        return new RootCommand("Charter — visual, reviewable plans your agent drafts, annotated in place.")
        {
            convert,
        };
    }

    // Print `charter convert`'s promotion report to STDERR (stdout keeps its single `Converted ...` line, exit
    // stays 0). For each section that promoted anything: one summary line, then — when any items were left as prose
    // (a complex/nested item convert emits verbatim rather than forcing into a :::question) — a warning naming each
    // skipped item by its 1-based ordinal + a lead snippet, and the remedy. This is the whole point of Charter #34:
    // convert never silently drops the item, it tells you exactly what it left for hand/agent enrichment. ASCII
    // only, so the message is byte-stable across the Win/macOS/Linux console encodings CI runs on.
    private static void ReportConversion(ConvertResult conversion)
    {
        foreach (ConvertedSection section in conversion.Sections)
        {
            int total = section.Promoted + section.Skipped.Count;
            Console.Error.WriteLine(
                $"charter convert: '{section.Heading}' -- promoted {section.Promoted} of {total} item(s).");

            if (section.Skipped.Count == 0)
            {
                continue;
            }

            Console.Error.WriteLine(
                $"charter convert: warning: left {section.Skipped.Count} item(s) as prose (complex/nested structure), not promoted to :::question:");
            foreach (SkippedItem skipped in section.Skipped)
            {
                Console.Error.WriteLine($"  - item {skipped.Ordinal}: \"{skipped.LeadSnippet}\"");
            }

            Console.Error.WriteLine(
                "  Promote these by hand, or let your authoring agent enrich them (see the charter skill).");
        }
    }

    // Builds the root command hosting the `recap` subcommand: git diff -> .charter.md seed (Charter #1).
    private static RootCommand BuildRecapRoot()
    {
        var rangeArgument = new Argument<string>("range")
        {
            Description =
                "The revision range to recap, as git would take it: 'main..HEAD' (that range's commits), "
                + "or a single ref like 'HEAD~3' or 'main' (that ref against the working tree).",
        };
        var outOption = new Option<string>("--out", "-o")
        {
            Description = "Path to write the .charter.md seed.",
            Required = true,
        };
        var repoOption = new Option<string>("--repo", "-C")
        {
            Description = "Repository directory to read (defaults to the current directory).",
        };
        var maxLinesOption = new Option<int>("--max-diff-lines")
        {
            Description =
                "Per-file cap on emitted diff lines, so a large branch stays reviewable in a browser. "
                + $"Defaults to {DiffRecap.DefaultMaxDiffLinesPerFile}; 0 means no cap. Whatever a cap hides is "
                + "always reported, never silently dropped.",
            DefaultValueFactory = _ => DiffRecap.DefaultMaxDiffLinesPerFile,
        };

        var recap = new Command("recap", "Recap a git range as a valid .charter.md seed (best-effort; an agent then enriches it).")
        {
            rangeArgument,
            outOption,
            repoOption,
            maxLinesOption,
        };

        recap.SetAction(parseResult => RunVerb("recap", () =>
        {
            string range = parseResult.GetValue(rangeArgument)!;
            string outputPath = parseResult.GetValue(outOption)!;
            string repo = parseResult.GetValue(repoOption) is { Length: > 0 } given
                ? given
                : Directory.GetCurrentDirectory();
            int maxLines = parseResult.GetValue(maxLinesOption);

            if (!Directory.Exists(repo))
            {
                Console.Error.WriteLine($"charter recap: repository directory not found: {repo}");
                return 1;
            }

            // git's own message is the useful one here — "unknown revision", "not a git repository" — so it is
            // surfaced verbatim rather than replaced with a Charter paraphrase of it.
            GitRead diff = RecapGit.Diff(repo, range);
            if (!diff.Ok)
            {
                Console.Error.WriteLine($"charter recap: could not read the diff for '{range}': {diff.Error}");
                return 1;
            }

            // An empty diff is a real answer, not a failure — but writing an empty recap would hand the reviewer a
            // document asserting a change that is not there, so it exits 1 with the reason instead.
            if (diff.Output.Trim().Length == 0)
            {
                Console.Error.WriteLine($"charter recap: '{range}' has no changes to recap.");
                return 1;
            }

            RecapResult recapResult = DiffRecap.Build(
                range, diff.Output, RecapGit.Commits(repo, range), maxLines);
            string seed = CharterFormat.EnsureVersionMarker(recapResult.Markdown);

            string? outputDir = Path.GetDirectoryName(Path.GetFullPath(outputPath));
            if (!string.IsNullOrEmpty(outputDir))
            {
                Directory.CreateDirectory(outputDir);
            }

            File.WriteAllText(outputPath, seed);
            Console.WriteLine($"Recapped {range} -> {outputPath}");

            ReportRecap(recapResult);
            return 0;
        }));

        return new RootCommand("Charter — visual, reviewable plans your agent drafts, annotated in place.")
        {
            recap,
        };
    }

    // Print `charter recap`'s report to STDERR (stdout keeps its single `Recapped ...` line, exit stays 0). Two
    // kinds of line, and both exist for the same reason `charter convert` reports its skipped items: a seed that
    // looks complete but is not would have the reviewer annotate a change they have not fully seen.
    //   - COVERAGE: what the seed does not contain (a capped file, a binary file).
    //   - ENRICHMENT: what only an agent can add. The seed is every fact the diff states and nothing more; the
    //     summary, the grouping, the :::diagram and the questions the change raises are judgment, and Charter's
    //     binary holds no model. Saying so explicitly is what stops a raw seed being mistaken for a finished recap.
    private static void ReportRecap(RecapResult recap)
    {
        foreach (string note in recap.Notes)
        {
            Console.Error.WriteLine($"charter recap: warning: {note}");
        }

        Console.Error.WriteLine(
            $"charter recap: seeded {recap.Files.Count} file(s). This is the MECHANICAL half -- enrich it before "
            + "review: a summary of what changed and why, a theme-level grouping, a :::diagram where the shape "
            + "changed, and :::question blocks for what the reviewer must decide (see the charter skill's "
            + "recap reference).");
    }

    // Reads a --answers JSON file — a flat object mapping question id -> an array of answer value strings, e.g.
    // {"q1": ["A"], "q2": ["some free-text answer"]} — into the dictionary HandoffMarkdown.Emit resolves each
    // :::question against, PLUS the hash of the exact text that dictionary came from. This shape is
    // DELIBERATELY minimal and distinct from Charter.Server.Answer: `charter handoff` is an offline,
    // file-in/file-out command with no dependency on a running review server, so the file is hand-authored
    // rather than drained from the API.
    //
    // A thin wrapper over Charter.Core's kernel, and thin ON PURPOSE (Charter #187): the parse and the hash
    // must provably see ONE string. Reading the file once here and hashing it again in the manifest would be a
    // TOCTOU whose only symptom is a manifest certifying a resolution nobody ran, and passing a dictionary and
    // a hash as separate arguments would let a caller pair one file's values with another file's hash.
    private static HandoffAnswers ReadAnswers(string answersPath)
    {
        // Bytes once, so the encoding sniff, the decode and the hash all describe ONE snapshot of the file.
        byte[] bytes = File.ReadAllBytes(answersPath);

        if (HandoffAnswers.EncodingWarning(bytes) is { } warning)
        {
            Console.Error.WriteLine($"charter handoff: warning: {warning}");
        }

        return HandoffAnswers.Read(HandoffAnswers.Decode(bytes));
    }

    /// <summary>The line that carries a relayed review's public URL. Agents read the URL after the prefix.</summary>
    internal const string RelayReadyPrefix = "Charter review relay ready: ";

    // Open the outbound tunnel for a relayed review and print its public URL. Returns null (after saying why on
    // stderr) when the relay refuses or cannot be reached; the loopback review is already up and stays up.
    private static (RelayTunnel? Tunnel, string? PublicUrl) StartRelayTunnel(
        RelayAccount account, ReviewSession session, Uri localAddress)
    {
        var directory = RelayConfig.DefaultDirectory();
        var tunnel = new RelayTunnel(
            new RelayTunnelOptions
            {
                RelayUrl = new Uri(account.Url),
                Token = account.Token,
                ReviewId = RelayConfig.ReviewIdFor(directory, session.SourcePath),
                PlanName = Path.GetFileName(session.SourcePath),
                LocalAddress = localAddress,
                Key = session.Key.Value,
            },
            message => Console.Error.WriteLine($"charter review: {message}"));

        try
        {
            var ready = tunnel.StartAsync();
            if (!ready.Wait(TimeSpan.FromSeconds(20)))
            {
                throw new TimeoutException("the relay did not answer within 20 seconds");
            }

            Console.WriteLine(RelayReadyPrefix + ready.Result);
            Console.Out.Flush();
            return (tunnel, ready.Result);
        }
        catch (Exception ex)
        {
            var cause = ex is AggregateException { InnerException: not null } aggregate ? aggregate.InnerException! : ex;
            Console.Error.WriteLine(
                $"charter review: could not relay this review through {account.Url} ({cause.Message}). "
                + "It is still being served on loopback.");
            tunnel.DisposeAsync().AsTask().GetAwaiter().GetResult();
            return (null, null);
        }
    }

    // Closes the relay tunnel when `review` exits, on every path.
    private sealed class TunnelLifetime(RelayTunnel? tunnel) : IDisposable
    {
        public void Dispose() => tunnel?.DisposeAsync().AsTask().GetAwaiter().GetResult();
    }

    // Builds the root command hosting the `review` subcommand wired to Charter.Server.ReviewServer.
    private static RootCommand BuildReviewRoot()
    {
        var inputArgument = new Argument<string>("input")
        {
            Description = "Path to the Charter plan (.charter.md) to serve for review.",
        };
        var noOpenOption = new Option<bool>("--no-open")
        {
            Description = "Serve the plan but do not open it in the default browser.",
        };
        var keepAnnotationsOption = new Option<bool>("--keep-annotations")
        {
            Description =
                "Restore queued annotations Charter judged to belong to a different document at this path "
                + "(none of their anchors resolve). Without it they are set aside and reported, never delivered.",
        };

        var relayOption = new Option<bool>("--relay")
        {
            Description =
                "Also make this review reachable from another device through the relay this machine is attached to "
                + "(`charter relay login <url>`). Off by default: without it Charter makes no outbound connection.",
        };

        var review = new Command("review", "Serve a Charter plan (.charter.md) read-only over the loopback review server.")
        {
            inputArgument,
            noOpenOption,
            keepAnnotationsOption,
            relayOption,
        };

        review.SetAction(parseResult => RunVerb("review", () =>
        {
            string inputPath = parseResult.GetValue(inputArgument)!;
            bool noOpen = parseResult.GetValue(noOpenOption);
            bool keepAnnotations = parseResult.GetValue(keepAnnotationsOption);
            bool relay = parseResult.GetValue(relayOption);

            if (!File.Exists(inputPath))
            {
                Console.Error.WriteLine($"charter review: input plan not found: {inputPath}");
                return 1;
            }

            // --relay with no relay attached is an error BEFORE anything starts: it must never fall back to a
            // loopback-only review that the person at the other device then cannot open (Charter #279).
            RelayAccount? relayAccount = null;
            if (relay)
            {
                relayAccount = RelayConfig.ReadAccount(RelayConfig.DefaultDirectory());
                if (relayAccount is null)
                {
                    Console.Error.WriteLine(
                        "charter review: --relay needs a relay, and this machine is not attached to one. "
                        + "Run `charter relay login <url>` first, or drop --relay for a loopback-only review.");
                    return 1;
                }
            }

            string planMarkdown = File.ReadAllText(inputPath);
            WarnOnVersionMarker("review", planMarkdown);
            WarnOnDuplicateQuestionIds("review", planMarkdown);
            WarnOnMissingRecommendation("review", planMarkdown);
            WarnOnWrongTypedFields("review", planMarkdown);
            WarnOnUntrackedDeferrals("review", planMarkdown);
            WarnOnNestedDirectives("review", planMarkdown);
            WarnOnUnservableLinks("review", planMarkdown, inputPath);

            // The session confines the served root to the plan's directory and mints a per-session capability
            // key; ReviewServer serves the rendered + SDK-injected plan on a loopback ephemeral port and gates
            // every request on that key. SidecarDirectory turns on durability (§1.6): the server persists its
            // queued annotations/answers to a server-owned sidecar under the per-user state dir and rehydrates
            // from it on start, so a review-process crash before drain loses nothing — and a solo reviewer's
            // answers survive to be applied later by `charter resolve`.
            var session = ReviewSession.Create(inputPath);
            using var server = ReviewServer.Start(
                session,
                new ReviewServerOptions
                {
                    SidecarDirectory = StateDirectory.Sidecars(),
                    ReviewLog = OpenReviewLog(session.SourcePath),
                    KeepStaleAnnotations = keepAnnotations,
                });

            ReportStaleAnnotations(server.StaleAnnotations);
            ReportRestoredQueue(server.Restored);

            // Register this running session in the per-user state dir so `charter poll` can discover it (address
            // + capability key + source path) WITHOUT the key ever crossing a command line. Written AFTER Start
            // (the address is now known) and — deliberately — before the ready line. Best-effort: a non-writable
            // state dir must not break `review`, so a write failure only warns and keeps serving.
            var sessionsDirectory = StateDirectory.Sessions();
            string? descriptorPath = null;
            try
            {
                descriptorPath = SessionRegistry.Write(
                    sessionsDirectory, SessionDescriptor.ForSession(session, server.Address));
            }
            catch (Exception ex)
            {
                Console.Error.WriteLine(
                    $"charter review: could not register the session for `charter poll` ({ex.Message}); still serving.");
            }

            // Handle Ctrl+C gracefully so the listener is disposed (port freed) and the descriptor removed on the
            // way out. Subscribed BEFORE the ready line so an interrupt arriving the instant the server is up is
            // still caught (rather than defaulting to abrupt termination that would orphan the descriptor).
            using var stop = new ManualResetEventSlim(false);
            Console.CancelKeyPress += (_, keyPress) =>
            {
                keyPress.Cancel = true;
                stop.Set();
            };

            // The capability URL: exactly http://127.0.0.1:<port>/?key=<key>. Agents PARSE this line, so it never
            // gains a parameter after the key — see ReviewSession.CapabilityUrl. The plan's name goes to the URL a
            // human opens instead, so that tab's address bar, history and bookmarks say which plan it is (#253).
            string reviewUrl = session.CapabilityUrl(server.Address);
            Console.WriteLine($"Charter review server ready: {reviewUrl}");
            Console.Out.Flush();

            // The relay line comes AFTER the ready line, which agents parse and which must stay first. A relay
            // that cannot be reached does not stop the loopback review: it is reported and the review goes on.
            var (tunnel, relayUrl) = relayAccount is null
                ? (null, null)
                : StartRelayTunnel(relayAccount, session, server.Address);
            using var tunnelLifetime = new TunnelLifetime(tunnel);
            if (relayUrl is not null && descriptorPath is not null)
            {
                // So `charter sessions` can show where the review is reachable. Best-effort, like the first write.
                try
                {
                    SessionRegistry.Write(
                        sessionsDirectory, SessionDescriptor.ForSession(session, server.Address) with { RelayUrl = relayUrl });
                }
                catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
                {
                }
            }

            if (!noOpen)
            {
                TryOpenBrowser(session.BrowserUrl(server.Address));
            }

            // Keep serving until the process is stopped (Ctrl+C); remove the session descriptor on clean exit so a
            // subsequent `poll` does not have to prune it as stale.
            try
            {
                stop.Wait();
                return 0;
            }
            finally
            {
                if (descriptorPath is not null)
                {
                    SessionRegistry.Delete(descriptorPath);
                }
            }
        }));

        return new RootCommand("Charter — visual, reviewable plans your agent drafts, annotated in place.")
        {
            review,
        };
    }

    // Tell the reviewer, plainly, when a queued set of annotations was NOT rehydrated because it belongs to a
    // different document that used to live at this path (Charter #67 — the sidecar is keyed by path, so deleting a
    // plan and authoring a new one at the same name used to resurrect the dead document's notes, including ones
    // Charter's own anchor resolution had already marked orphaned). Nothing was destroyed: the queue is named, and
    // the reviewer chooses — restore it with --keep-annotations, or delete the file to be done with it.
    // Say what came BACK when a review server rehydrates its durability sidecar (Charter #120). ASCII only and on
    // stderr, like every other start-time notice; never changes an exit code.
    //
    // Charter already names the case where a queue is set ASIDE. Naming the case where one is RESTORED is the same
    // courtesy, and the incident behind #120 is why it is not optional: a reviewer's server was force-killed, every
    // one of their answers was recovered, and because nothing said so they reasonably concluded the answers were
    // destroyed. Making recovery visible is what lets a review server be killed and restarted freely.
    private static void ReportRestoredQueue(RestoredQueue? restored)
    {
        if (restored is null)
        {
            return;
        }

        var parts = new List<string>(2);
        if (restored.Answers > 0)
        {
            parts.Add($"{restored.Answers} answer(s)");
        }

        if (restored.Annotations > 0)
        {
            parts.Add($"{restored.Annotations} comment(s)");
        }

        Console.Error.WriteLine(
            $"charter review: restored {string.Join(" and ", parts)} from your previous session -- they are on the "
                + "page and still queued for the agent.");
    }

    private static void ReportStaleAnnotations(StaleAnnotationQueue? stale)
    {
        if (stale is null)
        {
            return;
        }

        Console.Error.WriteLine(
            $"charter review: {stale.Count} queued annotation(s) at this path were written against a different "
                + "document -- not one of their anchors resolves in this plan -- so they are NOT being served or "
                + "handed off.");
        Console.Error.WriteLine(
            stale.DurabilityDisabled
                ? $"charter review: they remain at {stale.PreservedAt}, which Charter could not copy aside, so this "
                    + "session runs WITHOUT durability rather than overwriting them. Move or delete that file, or "
                    + "re-run with --keep-annotations to restore them."
                : $"charter review: they are kept at {stale.PreservedAt}. Re-run with --keep-annotations to restore "
                    + "them into this session, or delete that file to discard them.");
    }

    // Open (or decline to open) the per-author review log beside the plan — the git-mediated team review's write
    // half. Charter READS git for the author identity (never writes git state: §5.1 permits the read and forbids
    // the mutation) and falls back to a clearly-marked machine-local identity when git cannot name the reviewer.
    //
    // SOLO IS THE PRIMARY USE CASE (§5.0), and that is binding here in two ways. It creates NOTHING: the .review/
    // directory comes into existence only if a record is actually written, so a reviewer who opens a plan and
    // writes nothing leaves no trace beside their file. And it says NOTHING: both the §7 permanence notice and the
    // identity warning fire only when the review directory is actually TRACKED by git — i.e. the reviewer has opted
    // into sharing. Untracked, gitignored, or not a repo means silent, and `charter review` behaves exactly as it
    // did before the review log existed. A review must NEVER fail for want of a log, so any failure only warns and
    // returns null.
    private static ReviewLogWriter? OpenReviewLog(string planPath)
    {
        try
        {
            var identity = GitIdentity.Resolve(Path.GetDirectoryName(planPath) ?? Directory.GetCurrentDirectory());
            var writer = new ReviewLogWriter(planPath, identity.Author);

            // A directory git already tracks means teammates' records are here and this reviewer is joining a
            // shared review — the only case in which "your identity means nothing to a teammate" is a real problem.
            if (!identity.FromGit && GitTracking.IsTracked(writer.ReviewDirectory))
            {
                Console.Error.WriteLine(
                    $"charter review: warning: {identity.Reason}; your comments will be attributed to the local "
                        + $"identity {identity.Author.Email}, which means nothing on a teammate's machine. Set "
                        + "`git config user.email` (and user.name) before reviewing as part of a team.");
            }

            // §7, stated when it becomes true rather than on every session: at the moment the FIRST record lands,
            // and only if that record is landing somewhere git tracks. Before the first write there is nothing
            // permanent to warn about; for a solo reviewer there never is.
            writer.OnFirstRecordWritten = () =>
            {
                if (!GitTracking.IsTracked(writer.ReviewDirectory))
                {
                    return;
                }

                Console.Error.WriteLine(
                    $"charter review: review comments are written to {writer.LogPath}, which git tracks -- they "
                        + "travel to your teammates by git and are permanent in history. For local-only review, add "
                        + $"'*{ReviewLogPaths.DirectorySuffix}/' to .gitignore.");
            };

            return writer;
        }
        catch (Exception ex)
        {
            Console.Error.WriteLine(
                $"charter review: could not open the review log beside the plan ({ex.Message}); reviewing "
                    + "local-only, and your comments will not travel to teammates.");
            return null;
        }
    }

    // Builds the root command hosting the `poll` subcommand wired to Charter.Cli.PollCommand (which orchestrates
    // Charter.Server's ReviewClient / SessionRegistry / PollEnvelope). The plan argument is OPTIONAL: omitted, poll
    // auto-selects the single live session. With a plan named and NO live session, poll falls back to the committed
    // review log beside it — the server-less read that lets an agent which is executing (not reviewing) pick up a
    // teammate's comments.
    private static RootCommand BuildPollRoot()
    {
        var inputArgument = new Argument<string?>("input")
        {
            Description = "Optional path to the Charter plan (.charter.md) to drain. Omitted: auto-select the single live session. Named: falls back to the plan's committed review log when no session is live.",
            Arity = ArgumentArity.ZeroOrOne,
        };
        var sessionOption = new Option<string?>("--session")
        {
            Description = "Path to an explicit session descriptor file to read instead of discovering by plan.",
        };
        var urlOption = new Option<string?>("--url")
        {
            Description = "Capability URL (http://127.0.0.1:PORT/?key=KEY) to drain directly, bypassing session discovery.",
        };
        var waitOption = new Option<bool>("--wait")
        {
            Description = "Run one native long-poll cycle for annotations before draining, instead of a non-blocking immediate drain. Live sessions only.",
        };
        var applyOption = new Option<bool>("--apply")
        {
            Description = "Write the drained answers INLINE into the plan's :::question blocks (atomic in-place write), resolving them.",
        };

        // #118 — `--wait` is ONE ~30s cycle, so covering a human review with it means re-invoking the verb 30-100
        // times, and nothing told an agent to. The workaround agents actually wrote — a shell loop inside one tool
        // call — is killable by a harness timeout, which used to lose the reviewer's annotations outright (#117).
        // `--watch` re-arms across cycles inside a single invocation, so one command covers a whole review.
        var watchOption = new Option<bool>("--watch")
        {
            Description = "Keep draining across long-poll cycles in ONE invocation until --for elapses or the process is stopped, emitting an envelope per cycle that has something in it. Implies --wait. Live sessions only.",
        };
        var forOption = new Option<string?>("--for")
        {
            Description = "How long --watch keeps listening, e.g. 45m, 2h, 90s. Default 2h. A review that outlives it just needs the command run again.",
        };

        var poll = new Command(
            "poll",
            "Drain queued review feedback (annotations + answers) from a live review session, or -- with no live "
                + "session -- read the plan's committed review log. Exit 0 drained, 2 nothing queued, 3 neither a "
                + "session nor a readable log, 4 drain state unknown, 5 --apply refused.")
        {
            inputArgument,
            sessionOption,
            urlOption,
            waitOption,
            applyOption,
            watchOption,
            forOption,
        };

        poll.SetAction(parseResult => RunVerb("poll", () =>
        {
            string? input = parseResult.GetValue(inputArgument);
            string? sessionPath = parseResult.GetValue(sessionOption);
            string? url = parseResult.GetValue(urlOption);
            bool wait = parseResult.GetValue(waitOption);
            bool apply = parseResult.GetValue(applyOption);
            bool watch = parseResult.GetValue(watchOption);
            string? forValue = parseResult.GetValue(forOption);

            if (!watch && forValue is not null)
            {
                Console.Error.WriteLine("charter poll: --for only means anything with --watch.");
                return 1;
            }

            TimeSpan budget = PollCommand.DefaultWatchBudget;
            if (forValue is not null && !PollCommand.TryParseDuration(forValue, out budget))
            {
                Console.Error.WriteLine(
                    $"charter poll: could not read --for '{forValue}'. Use a duration like 90s, 45m, or 2h.");
                return 1;
            }

            return watch
                ? PollCommand.Watch(input, sessionPath, url, apply, budget)
                : PollCommand.Execute(input, sessionPath, url, wait, apply);
        }));

        return new RootCommand("Charter — visual, reviewable plans your agent drafts, annotated in place.")
        {
            poll,
        };
    }

    // `charter reply` — the agent's reply into a review thread (#106). Deliberately a WRITE of one record to the
    // agent's own author log and nothing else: it never edits the plan (single-writer), never contacts the review
    // server, and never settles the comment (a reply is not a state op — deciding a comment is DONE stays a
    // separate, deliberate `resolve`). That is what lets it be safe to call mid-review with a page open.
    private static RootCommand BuildReplyRoot()
    {
        var inputArgument = new Argument<string>("input")
        {
            Description = "Path to the Charter plan (.charter.md) whose review thread to reply in.",
        };

        var toOption = new Option<string>("--to")
        {
            Description =
                "The id of the comment being replied to (the `id` on a review-log comment, as delivered on the "
                + "`charter poll` envelope).",
            Required = true,
        };

        var bodyOption = new Option<string>("--body")
        {
            Description =
                "The reply text. Say what you did about the comment — accepted it, disagreed and why, or what you "
                + "need clarified. A reviewer reads this in the panel next to their own note.",
            Required = true,
        };

        var humanOption = new Option<bool>("--as-human")
        {
            Description =
                "Attribute the reply to the human reviewer rather than to an agent. Off by default: this verb "
                + "exists for the AGENT's voice, and mislabelling it would put words in the reviewer's mouth.",
        };

        var reply = new Command(
            "reply",
            "Reply to a review comment in its thread — the agent's channel to accept, push back, or ask for clarification without touching the plan.")
        {
            inputArgument,
            toOption,
            bodyOption,
            humanOption,
        };

        reply.SetAction(parseResult => RunVerb("reply", () =>
        {
            string inputPath = parseResult.GetValue(inputArgument)!;

            if (!File.Exists(inputPath))
            {
                Console.Error.WriteLine($"charter reply: input plan not found: {inputPath}");
                return 1;
            }

            string target = parseResult.GetValue(toOption)!;
            string body = parseResult.GetValue(bodyOption)!;

            if (string.IsNullOrWhiteSpace(body))
            {
                Console.Error.WriteLine("charter reply: --body is empty; a reply with nothing in it tells the reviewer nothing.");
                return 1;
            }

            // A review must never fail for want of a log (same contract as `charter review`), but `reply` is a
            // verb whose ENTIRE purpose is to write one — so here a null writer is a real failure, not a silent
            // no-op. Reporting success while saying nothing to the reviewer is the exact defect #106 is about.
            ReviewLogWriter? writer = OpenReviewLog(inputPath);
            if (writer is null)
            {
                Console.Error.WriteLine(
                    $"charter reply: could not open the review log beside {inputPath}; nothing was written.");
                return 1;
            }

            string actor = parseResult.GetValue(humanOption) ? ReviewActors.Human : ReviewActors.Agent;
            ReviewRecord written = writer.AppendReply(target, body, actor);

            Console.WriteLine($"Replied to {target} as {actor} ({written.Id}) -> {writer.LogPath}");
            return 0;
        }));

        return new RootCommand("Charter — visual, reviewable plans your agent drafts, annotated in place.")
        {
            reply,
        };
    }

    // Builds the root command hosting the `resolve` subcommand wired to Charter.Cli.ResolveCommand (which applies
    // a solo reviewer's queued answers inline, via a live server or the durable sidecar).
    private static RootCommand BuildResolveRoot()
    {
        var inputArgument = new Argument<string>("input")
        {
            Description = "Path to the Charter plan (.charter.md) whose queued answers to apply inline.",
        };

        var applyStaleOption = new Option<bool>("--apply-stale-answers")
        {
            Description =
                "Apply queued answers even when their :::question has CHANGED SHAPE since they were given (its "
                + "title, mode, target or options differ). Without it such answers are reported and left queued, "
                + "never written into the plan and never discarded.",
        };

        // The exit codes `resolve` has always returned and never documented anywhere a caller looks (Charter
        // #173). Worded from ReviewExitCodes, which stays the normative source; this is where a pipeline
        // author reads it.
        var resolve = new Command(
            "resolve",
            "Apply a solo reviewer's queued :::question answers INLINE into the plan (single-writer-safe; via a "
                + "live review server or the durable sidecar). Exit codes: "
                + ReviewExitCodes.Drained + " at least one answer was applied; "
                + ReviewExitCodes.CleanEmpty + " a queue was found and it was EMPTY (a clean no-op); "
                + ReviewExitCodes.NoSession + " no live review session and no readable sidecar for this plan; "
                + ReviewExitCodes.DrainFailed + " the drain could not complete, so the queue state is UNKNOWN "
                + "-- never read this as 'nothing queued'; "
                + ReviewExitCodes.ApplyFailed + " the inline apply did not happen: it either FAILED (duplicate "
                + "question ids, a concurrent external edit, an I/O error) or was REFUSED because a queued "
                + "answer's :::question changed shape -- either way the answers are PRESERVED and stderr says "
                + "which; 1 a generic verb error. "
                + ExitCodeVocabularyNote)
        {
            inputArgument,
            applyStaleOption,
        };

        resolve.SetAction(parseResult => RunVerb("resolve", () =>
        {
            string inputPath = parseResult.GetValue(inputArgument)!;

            if (!File.Exists(inputPath))
            {
                Console.Error.WriteLine($"charter resolve: input plan not found: {inputPath}");
                return 1;
            }

            return ResolveCommand.Execute(inputPath, parseResult.GetValue(applyStaleOption));
        }));

        return new RootCommand("Charter — visual, reviewable plans your agent drafts, annotated in place.")
        {
            resolve,
        };
    }

    // Opens the served capability URL in the system default browser. Best-effort: a headless or
    // browser-less environment just gets a stderr hint (stdout stays the single ready line).
    private static void TryOpenBrowser(string url)
    {
        try
        {
            if (RuntimeInformation.IsOSPlatform(OSPlatform.Windows))
            {
                Process.Start(new ProcessStartInfo(url) { UseShellExecute = true });
            }
            else if (RuntimeInformation.IsOSPlatform(OSPlatform.OSX))
            {
                Process.Start("open", url);
            }
            else
            {
                Process.Start("xdg-open", url);
            }
        }
        catch (Exception ex)
        {
            Console.Error.WriteLine($"charter review: could not open a browser automatically ({ex.Message}). Open {url} manually.");
        }
    }
}
