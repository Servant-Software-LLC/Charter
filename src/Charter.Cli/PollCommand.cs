using Charter.Server;

namespace Charter.Cli;

/// <summary>
/// Orchestrates <c>charter poll</c>: discover the running review session (registry, explicit descriptor, or
/// <c>--url</c>), prove it live via <see cref="ReviewClient"/>, drain queued annotations + answers + the
/// reviewer's round hand-off, and emit the single stdout envelope — and, under <c>--apply</c>, write the
/// drained answers INLINE into the plan's <c>:::question</c> blocks (the living-document write, via
/// <see cref="QuestionResolution.ApplyToFile"/>). The server-facing pieces live in Charter.Server; this only
/// sequences them and maps outcomes to exit codes.
/// </summary>
internal static class PollCommand
{
    // The single clean stderr line for the no-session case; stdout still carries a session:null envelope.
    private const string NoSessionMessage = "charter poll: no running review session.";

    // Per-liveness-probe budget; short because a live loopback server answers instantly.
    // The OUTER budget for one probe. Must stay >= ReviewClient.ProbeTimeout, or it becomes the binding
    // deadline and the inner one's reasoning is silently overridden -- it was 5s against an inner 3s,
    // which is how the effective probe deadline came to be a number stated nowhere (Charter #217).
    private static readonly TimeSpan ProbeDeadline = TimeSpan.FromSeconds(30);

    // Drain budgets: a generous bound for one --wait long-poll cycle (server long-polls ~30s), a short one
    // for the non-blocking immediate drain. Both are upper guards, not fixed sleeps — the server responds as
    // soon as it has (or decides it has no) data.
    private static readonly TimeSpan WaitDrainDeadline = TimeSpan.FromSeconds(45);
    private static readonly TimeSpan ImmediateDrainDeadline = TimeSpan.FromSeconds(15);


    /// <summary>How long <c>--watch</c> listens when <c>--for</c> is not given.</summary>
    public static readonly TimeSpan DefaultWatchBudget = TimeSpan.FromHours(2);

    /// <summary>
    /// Parse a duration like <c>90s</c>, <c>45m</c>, <c>2h</c>. A bare number is seconds. Deliberately tiny —
    /// this is a CLI convenience, not a scheduling language.
    /// </summary>
    public static bool TryParseDuration(string? text, out TimeSpan value)
    {
        value = default;
        if (string.IsNullOrWhiteSpace(text))
        {
            return false;
        }

        var trimmed = text.Trim();
        var unit = char.ToLowerInvariant(trimmed[^1]);
        var digits = char.IsDigit(unit) ? trimmed : trimmed[..^1];

        if (!double.TryParse(digits, System.Globalization.NumberStyles.Float,
                System.Globalization.CultureInfo.InvariantCulture, out var amount) || amount <= 0)
        {
            return false;
        }

        value = unit switch
        {
            's' => TimeSpan.FromSeconds(amount),
            'm' => TimeSpan.FromMinutes(amount),
            'h' => TimeSpan.FromHours(amount),
            _ when char.IsDigit(unit) => TimeSpan.FromSeconds(amount),
            _ => TimeSpan.Zero,
        };

        return value > TimeSpan.Zero;
    }

    /// <summary>
    /// Keep draining across long-poll cycles in ONE invocation until <paramref name="budget"/> elapses (#118).
    /// <para>
    /// <c>--wait</c> is a single ~30s cycle, so covering a human review with it meant re-invoking the verb
    /// 30-100 times — and nothing told an agent to, or gave it a stopping condition. The workaround agents
    /// actually wrote, a shell loop inside one tool call, is killable by a harness timeout; before #117 that
    /// silently lost the reviewer's annotations. This is the primitive that should have existed.
    /// </para>
    /// <para>
    /// Each cycle that has something emits its own envelope on its own line, so a consumer reads the stream
    /// exactly as it reads repeated <c>poll</c> invocations — no new wire shape. A quiet cycle emits nothing
    /// rather than a run of empty envelopes an agent would have to filter.
    /// </para>
    /// </summary>
    public static int Watch(string? input, string? sessionPath, string? url, bool apply, TimeSpan budget)
    {
        var deadline = DateTimeOffset.UtcNow + budget;
        var drainedAnything = false;

        // Charter #266: the answers this watch has already reported. Answers stay queued until --apply (or
        // `resolve`) folds them in, so without a cursor every cycle re-reported them AND every long-poll woke at
        // once on the non-empty queue: a busy loop of identical envelopes, ~300k lines in minutes.
        var answersCursor = new AnswersCursor();

        // Ctrl-C must be a clean stop, not a kill: the current cycle is allowed to finish so a batch already
        // in flight is acknowledged rather than left to be re-delivered.
        var stopping = false;
        ConsoleCancelEventHandler onCancel = (_, e) => { e.Cancel = true; stopping = true; };
        Console.CancelKeyPress += onCancel;

        try
        {
            while (!stopping && DateTimeOffset.UtcNow < deadline)
            {
                var cycleStarted = DateTimeOffset.UtcNow;
                var exit = ExecuteAsync(input, sessionPath, url, wait: true, apply, answersCursor)
                    .GetAwaiter().GetResult();

                // Defense in depth (#266): a long-poll that returns at once with nothing new is a bug somewhere —
                // an older server that ignores the cursor, or a wake signal left completed. Never spin on it:
                // pace such a cycle to MinimumQuietCycle, so the worst case is one request a second, not
                // thousands, against a server the reviewer is using.
                var elapsed = DateTimeOffset.UtcNow - cycleStarted;
                if (exit != ReviewExitCodes.Drained && elapsed < MinimumQuietCycle && !stopping)
                {
                    Thread.Sleep(MinimumQuietCycle - elapsed);
                }

                switch (exit)
                {
                    case ReviewExitCodes.Drained:
                        drainedAnything = true;
                        break;

                    // A quiet cycle is the NORMAL case — the reviewer is still reading. It is not the end of
                    // the review, and treating it as one is how an agent silently stops listening while the
                    // human believes it is there.
                    case ReviewExitCodes.CleanEmpty:
                        break;

                    // The session is gone: the reviewer closed `charter review`. That IS terminal for a watch,
                    // and continuing would spin against nothing.
                    case ReviewExitCodes.NoSession:
                        Console.Error.WriteLine("charter poll --watch: the review session ended; stopping.");
                        return drainedAnything ? ReviewExitCodes.Drained : ReviewExitCodes.NoSession;

                    // Anything else (drain unknown, apply refused/failed) is the caller's to decide about, and
                    // is loud by contract. Surface it rather than swallowing it in a loop.
                    default:
                        return exit;
                }
            }
        }
        finally
        {
            Console.CancelKeyPress -= onCancel;
        }

        if (stopping)
        {
            Console.Error.WriteLine("charter poll --watch: stopped.");
        }
        else
        {
            Console.Error.WriteLine(
                $"charter poll --watch: listened for {budget}; run it again to keep watching.");
        }

        return drainedAnything ? ReviewExitCodes.Drained : ReviewExitCodes.CleanEmpty;
    }

    /// <summary>The shortest a quiet <c>--watch</c> cycle may take; a faster one is paced (Charter #266).</summary>
    internal static readonly TimeSpan MinimumQuietCycle = TimeSpan.FromSeconds(1);

    /// <summary>Run the verb synchronously (the System.CommandLine action is sync). Returns the exit code.</summary>
    public static int Execute(string? input, string? sessionPath, string? url, bool wait, bool apply)
        => ExecuteAsync(input, sessionPath, url, wait, apply, answersCursor: null).GetAwaiter().GetResult();

    /// <summary>
    /// What a <c>--watch</c> has already reported of the answer queue (Charter #266). <see cref="Since"/> is the
    /// server's answer total at the last report, sent back as <c>answersSince</c> so the long-poll waits for a
    /// NEW answer; <see cref="Seen"/> is the fallback for a server too old to send a total.
    /// </summary>
    internal sealed class AnswersCursor
    {
        public long? Since { get; set; }

        public HashSet<string> Seen { get; } = new(StringComparer.Ordinal);

        /// <summary>
        /// The answers in <paramref name="peeked"/> this watch has not reported yet, given the server's
        /// <paramref name="total"/>. The pending buffer is append-only, so the new answers are its TAIL: the
        /// last <c>total - Since</c>. A total below the cursor means a different store (a restarted server),
        /// so everything in it is new.
        /// </summary>
        public IReadOnlyList<Answer> Unreported(IReadOnlyList<Answer> peeked, long? total)
        {
            if (total is { } t)
            {
                var fresh = Since is { } since && t >= since ? t - since : peeked.Count;
                var take = (int)Math.Clamp(fresh, 0, peeked.Count);
                return take == peeked.Count ? peeked : peeked.Skip(peeked.Count - take).ToArray();
            }

            return peeked.Where(answer => !Seen.Contains(Key(answer))).ToArray();
        }

        /// <summary>Record that <paramref name="reported"/> are on stdout, and advance to <paramref name="total"/>.</summary>
        public void Advance(IReadOnlyList<Answer> reported, long? total)
        {
            Since = total;
            foreach (var answer in reported)
            {
                Seen.Add(Key(answer));
            }
        }

        // The decision itself: a re-answer to the same question with different values is news.
        private static string Key(Answer answer)
            => answer.QuestionId + "\u0001" + answer.Mode + "\u0001" + string.Join("\u0001", answer.Values ?? []);
    }

    // Emitted at most once per process, on stderr only, when stdout is a terminal (Charter #144).
    private static bool _humanNoticeShown;

    /// <summary>
    /// Tell a human what they have just started, when the evidence says a human started it.
    /// </summary>
    /// <remarks>
    /// <para>
    /// <c>poll</c> is Charter's agent IPC, and the review page used to hand a human its raw command line. Run
    /// in a terminal it works PERFECTLY — a wall of single-line JSON envelopes, one every ~30s forever — and
    /// it consumes the round: annotations drain destructively, so two review notes went into a console nobody
    /// was reading and nothing said so. The page now hands over <c>/charter-drain</c> instead, but the verb
    /// stays runnable, so it must stop being silent about what it just did.
    /// </para>
    /// <para>
    /// <b>stderr only, and stdout stays byte-identical.</b> Every agent consuming this verb parses stdout; a
    /// word of prose there would break them. A redirected stdout is the signal that a program is reading, so
    /// the notice appears only for an interactive terminal.
    /// </para>
    /// </remarks>
    private static void NoticeIfAHumanIsWatching(bool apply)
    {
        // A redirected stdout means a PROGRAM is reading the envelopes. Only an attached terminal implies a
        // person. That one-line read is the sole untested part of this — a test host captures stdout by
        // construction, so `IsOutputRedirected` is always true under xunit and the interactive branch cannot
        // be reached from there. Everything downstream of the decision takes it as a parameter instead.
        WriteHumanNotice(!Console.IsOutputRedirected, apply, Console.Error);
    }

    /// <summary>
    /// Write the human-facing notice to <paramref name="writer"/> when <paramref name="humanIsWatching"/>,
    /// at most once per process. Separated from the terminal detection so the message and the once-only
    /// guarantee are testable without a tty.
    /// </summary>
    internal static void WriteHumanNotice(bool humanIsWatching, bool apply, TextWriter writer)
    {
        ArgumentNullException.ThrowIfNull(writer);
        if (!humanIsWatching || _humanNoticeShown)
        {
            return;
        }

        _humanNoticeShown = true;
        writer.WriteLine(
            "charter poll: this is the AGENT's channel, not a human one -- it prints one JSON envelope per "
                + "cycle and DRAINS the review round as it goes. Annotations are removed from the queue and "
                + "are not written anywhere: whatever scrolls past here is the only copy, and the reviewer "
                + "will be told their notes were delivered."
                + (apply ? " (Question answers ARE applied inline to the plan, so those are safe.)" : string.Empty));
        writer.WriteLine(
            "charter poll: if you meant to hand this review to your agent, send it `/charter-drain <plan>` "
                + "instead -- the review page offers that line ready to paste.");
    }

    /// <summary>Test seam: forget that the notice was shown, so a second case can observe it.</summary>
    internal static void ResetHumanNoticeForTests() => _humanNoticeShown = false;

    private static async Task<int> ExecuteAsync(
        string? input, string? sessionPath, string? url, bool wait, bool apply, AnswersCursor? answersCursor)
    {
        NoticeIfAHumanIsWatching(apply);

        var resolution = await ResolveSessionAsync(input, sessionPath, url).ConfigureAwait(false);

        // THE PROBE COULD NOT TELL (Charter #217). Reported before the no-session path below, because that
        // path's whole claim — "no running review session" — is one this branch has no evidence for. Exit 4,
        // whose documented meaning is already "the state is UNKNOWN, not empty"; the honest post-condition is
        // identical, so it keeps the vocabulary rather than inventing a fourth meaning. The committed review
        // log is deliberately NOT consulted here: falling back to it would answer a different question
        // (what was committed) while the one that was asked (what is queued live) stays unanswered.
        if (resolution.Unknown)
        {
            Console.Error.WriteLine(
                "charter poll: the review session did not answer in time — the session state is unknown, so "
                    + "this is NOT a report that no session is running. Nothing was pruned. Retry, or pass "
                    + "--url to probe one address directly.");
            Console.WriteLine(PollEnvelope.Serialize(null, Array.Empty<Annotation>(), Array.Empty<Answer>()));
            return ReviewExitCodes.DrainFailed;
        }

        if (resolution.Client is null)
        {
            // A LIVE session always takes precedence; only once none was found does the committed review log
            // become the source. With a plan named, read it — this is the step that closes the loop, because
            // the agent reading a teammate's comments is EXECUTING, not running `charter review`.
            if (!resolution.Ambiguous && !string.IsNullOrEmpty(input))
            {
                var fromLog = DrainReviewLog(input);
                if (fromLog is not null)
                {
                    return fromLog.Value;
                }
            }

            // No live session, and no readable log (or none asked for). Emit the parseable session:null
            // envelope either way so an agent always gets JSON, and exit 3.
            if (!resolution.Ambiguous)
            {
                Console.Error.WriteLine(NoSessionMessage);
            }

            Console.WriteLine(PollEnvelope.Serialize(null, Array.Empty<Annotation>(), Array.Empty<Answer>()));
            return ReviewExitCodes.NoSession;
        }

        using var client = resolution.Client;
        using var drainCts = new CancellationTokenSource(wait ? WaitDrainDeadline : ImmediateDrainDeadline);

        // Annotations drain destructively (ephemeral notes the agent acts on by editing) — the drain is the
        // hand-off, and the reviewer's in-page panel manages them only BEFORE it (edit/retract a still-pending
        // note; once drained they are the agent's). Answers are PEEKED —
        // reported but NOT removed — so a plain poll can never strand an answer with no durable home; they are
        // removed server-side only after a successful --apply commit (§1.6). A drain that could not complete
        // reports an Error (never a silent empty), so a transient failure is not mistaken for "nothing queued".
        var annotations = await client
            .DrainAnnotationsAsync(wait, answersCursor?.Since, drainCts.Token)
            .ConfigureAwait(false);
        var answers = await client.PeekAnswersAsync(drainCts.Token).ConfigureAwait(false);

        // A one-shot poll reports every queued answer, as it always has. A --watch reports only the ones it has
        // not reported before (Charter #266); --apply below still applies the whole peeked queue.
        var reportedAnswers = answersCursor is null
            ? answers.Items
            : answersCursor.Unreported(answers.Items, answers.Total);

        // The reviewer's explicit round HAND-OFF ("Send to agent" in the review page), read AFTER the drain so
        // a hand-off made while a --wait poll was outstanding is reported by the very cycle it woke. Like the
        // other drains it reports its own failure rather than a silent "no hand-off".
        var handoff = await client.PeekReviewSubmissionAsync(drainCts.Token).ConfigureAwait(false);
        var submission = handoff.Items.Count > 0 ? handoff.Items[0] : null;
        var drainError = annotations.Error ?? answers.Error ?? handoff.Error;

        // --apply is the living-document write: peek → apply → commit. resolution.Session (non-null whenever
        // Client is) carries the server-reported SourcePath, so this locates the plan even on the --url path.
        // Skipped when nothing was answered (no spurious rewrite). A refused apply PRESERVES the answers (never
        // committed) and exits with a distinct code so the reviewer's decision is recoverable, not lost.
        AnswerApplication.ApplyResult? applied = null;
        IReadOnlyList<Answer> staleAnswers = Array.Empty<Answer>();
        IReadOnlyList<Answer> unmatchedAnswers = Array.Empty<Answer>();
        try
        {
            if (apply && answers.Items.Count > 0)
            {
                // Charter #203: refuse an answer whose :::question the block model cannot see at all. Checked
                // FIRST, because it is the case where "the apply succeeded" is not merely unhelpful but false —
                // Apply matches nothing, returns byte-identical markdown, and the commit then removes the answer
                // from the store and the sidecar while this verb exits 0. There is no --apply-stale-answers
                // escape for it: the write cannot land, so forcing it would only destroy the decision again.
                unmatchedAnswers = AnswerApplication.FindUnmatched(resolution.Session!.SourcePath, answers.Items);

                // Charter #75 item 3: refuse to fold in a decision whose :::question is no longer the one the
                // reviewer was asked. The agent gets the refusal, not an override — `charter resolve
                // --apply-stale-answers` is the human's verb for saying "apply it anyway", and an autonomous
                // loop must not be able to write a stale decision into the plan on its own say-so.
                staleAnswers = unmatchedAnswers.Count > 0
                    ? Array.Empty<Answer>()
                    : AnswerApplication.FindStale(resolution.Session!.SourcePath, answers.Items);

                if (unmatchedAnswers.Count == 0 && staleAnswers.Count == 0)
                {
                    applied = await AnswerApplication
                        .ApplyAndCommitAsync(client, resolution.Session!, answers.Items, drainCts.Token)
                        .ConfigureAwait(false);
                }
            }
        }
        finally
        {
            // stdout: always exactly one envelope (key omitted), on EVERY path — the finally is what keeps that
            // true even if the apply throws. VERBATIM server wire shapes, no reshaping. A non-null drainError
            // rides the envelope so the caller sees WHY a drain came back empty.
            //
            // Emitted AFTER the --apply write, and re-resolved against the file that write left behind: the
            // drain resolved each annotation's sourceLine against the plan as it was moments ago, and this same
            // invocation may have just shifted every line below an answered :::question. Handing the agent the
            // pre-apply line makes it edit the wrong block (Charter #49). The apply's own failure still never
            // suppresses the envelope — the reported answers are the primary contract, the write is the effect.
            var reported = applied is { Applied: true }
                ? await AnchorResolution
                    .ResolveAgainstFileAsync(annotations.Items, resolution.Session!.SourcePath)
                    .ConfigureAwait(false)
                : annotations.Items;

            Console.WriteLine(
                PollEnvelope.Serialize(resolution.Session, reported, reportedAnswers, drainError, submission));
        }

        // Advanced only on a clean peek: a failed one says nothing about what is queued, and the cycle after it
        // must report from the same point.
        if (answers.Error is null)
        {
            answersCursor?.Advance(reportedAnswers, answers.Total);
        }

        // #117 — the annotations are now on stdout, so the batch is safe to release. Ordering is the whole
        // point and it matches what the review-log path already does: EMIT, then commit. Acking before the
        // write would restore the at-most-once hole this fixes — a broken pipe, a Ctrl-C, or a harness-killed
        // shell loop in that window would lose the reviewer's comments permanently, with the queue reporting
        // empty and the plan unchanged. Until the ack lands the batch stays in flight and the next drain
        // re-delivers it; a duplicate is recoverable, a dropped comment is not.
        //
        // Skipped on a failed drain for the same reason the hand-off ack is: when the queue state is unknown,
        // nothing has really been delivered.
        if (drainError is null)
        {
            await client.AckAnnotationsAsync(annotations.Sequence, drainCts.Token).ConfigureAwait(false);
        }

        // The hand-off has now been REPORTED, so clear it: it marks one round, not a standing state, and an
        // uncleared marker would tell the agent "the human is done" on every later poll. Cleared only on a
        // CLEAN drain — when the queue state is unknown the agent has not really been told — and a failed ack
        // is deliberately non-fatal: the marker stays and is reported again (at-least-once, the safe
        // direction, exactly as the answers commit behaves).
        if (submission is not null && drainError is null)
        {
            await client.AckReviewSubmissionAsync(submission.Sequence, drainCts.Token).ConfigureAwait(false);
        }

        if (unmatchedAnswers.Count > 0)
        {
            Console.Error.WriteLine(
                $"charter poll: refusing --apply: {AnswerApplication.UnmatchedAnswerReason(unmatchedAnswers)}");
            Console.Error.WriteLine(
                "charter poll: the queued answers remain in the review store; fix the plan so every answered "
                + "question is a top-level :::question block, then re-run 'charter poll --apply'.");
            return ReviewExitCodes.ApplyFailed;
        }

        if (staleAnswers.Count > 0)
        {
            Console.Error.WriteLine($"charter poll: refusing --apply: {AnswerApplication.StaleAnswerReason(staleAnswers)}");
            Console.Error.WriteLine(
                "charter poll: the queued answers remain in the review store. Ask the reviewer to re-answer them "
                + "in 'charter review', or have them run 'charter resolve <plan> --apply-stale-answers'.");
            return ReviewExitCodes.ApplyFailed;
        }

        if (applied is { Applied: false } refused)
        {
            Console.Error.WriteLine($"charter poll: apply failed: {refused.Error}");
            Console.Error.WriteLine(
                "charter poll: the queued answers remain in the review store; fix the plan and re-run "
                + "'charter poll --apply' (or 'charter resolve') to retry.");
            return ReviewExitCodes.ApplyFailed;
        }

        if (applied is { Applied: true, Committed: false })
        {
            Console.Error.WriteLine(
                "charter poll: applied the answers inline, but could not remove them from the review store; "
                + "they may be re-reported until the next successful drain (a re-apply is idempotent).");
        }

        // A failed drain outranks the clean-empty verdict: the queue state is unknown, so never report
        // "nothing queued". Distinct exit 4 so an agent does not hand off on a false negative.
        if (drainError is not null)
        {
            Console.Error.WriteLine(
                $"charter poll: {drainError}; the queue state is unknown — not reporting 'nothing queued'.");
            return ReviewExitCodes.DrainFailed;
        }

        // A reviewer's round hand-off counts as something arriving even when both queues are empty (they may
        // already have been drained): "the human says this round is done" is exactly what the agent is
        // waiting for, so it must not be reported as a clean-empty nothing-happened.
        return annotations.Items.Count + reportedAnswers.Count >= 1 || submission is not null
            ? ReviewExitCodes.Drained
            : ReviewExitCodes.CleanEmpty;
    }

    /// <summary>
    /// The server-less read: fold the committed <c>&lt;plan&gt;.review/*.jsonl</c> logs and emit the SAME
    /// envelope shape, or null when there is no log beside <paramref name="planPath"/> and this machine has
    /// never been handed a record from one (which leaves the caller on the unchanged no-session path, exit 3 —
    /// "no session AND no readable log" is still "nothing to drain", and an agent that branches on 3 keeps
    /// behaving as it does today).
    /// </summary>
    /// <remarks>
    /// <para>
    /// Exit codes are unchanged in meaning: comments reported ⇒ 0, a readable log with nothing new ⇒ 2, a log
    /// that could not be READ ⇒ 4 (the review state is unknown, never "nothing queued"). The envelope's
    /// <c>session</c> is null because there genuinely is none; the additive <c>source: "review-log"</c> field
    /// is what distinguishes this from the no-session case without changing any existing field.
    /// </para>
    /// <para>
    /// <b>Charter #221 widens the CAUSE of the 4, not its meaning.</b> A review directory that has gone away
    /// under a machine that was reading it — a branch switch, a checkout replacing the tree, a pull in flight —
    /// is a log that could not be read, so it takes the same exit 4 as a locked log file. It used to come back
    /// as "no readable log" (3), and once the directory existed-but-emptied it would have come back as a
    /// confident clean empty (2): both told the agent something about the reviewer that nothing had verified.
    /// The genuinely empty <c>.review/</c> keeps its 2 — that queue WAS looked into.
    /// </para>
    /// </remarks>
    private static int? DrainReviewLog(string planPath)
    {
        var consumedDirectory = StateDirectory.Consumed();

        ReviewLogDrainResult drain;
        try
        {
            drain = ReviewLogDrain.Drain(planPath, consumedDirectory);
        }
        catch (Exception ex)
        {
            // A ledger this machine cannot read must not swallow a teammate's comments; report it as a failed
            // drain (state unknown) rather than as an empty one.
            drain = new ReviewLogDrainResult(
                Array.Empty<Annotation>(), HasLog: true, DrainError: ex.Message, Delivered: Array.Empty<string>());
        }

        if (!drain.HasLog)
        {
            return null;
        }

        // No live session, so no round hand-off can exist: `reviewSubmission` is null by construction here,
        // and `source` is named because the envelope now carries BOTH additive fields.
        Console.WriteLine(PollEnvelope.Serialize(
            null,
            drain.Annotations,
            Array.Empty<Answer>(),
            drain.DrainError,
            source: PollEnvelope.ReviewLogSource));

        // Only NOW are these comments delivered. Recording consumption before the write would make the read
        // at-most-once: a broken pipe or a killed process in that window would lose a committed objection on
        // this machine permanently, and every later poll would report a clean empty. A repeat is recoverable;
        // a silent loss is not — the design's asymmetry, applied to delivery.
        try
        {
            ReviewLogDrain.ConfirmDelivered(planPath, consumedDirectory, drain.Delivered);
        }
        catch (Exception ex)
        {
            Console.Error.WriteLine(
                $"charter poll: reported {drain.Annotations.Count} review comment(s) but could not record them "
                + $"as delivered ({ex.Message}); they will be reported again on the next poll.");
        }

        // #81 — say it. The defect this guards was that a replaced checkout silently inherited the previous
        // one's consumption ledger and never saw its teammates' committed comments. A reset that is itself
        // silent would only relocate the surprise: the reader would get a burst of history with no idea why.
        // Not an error and not an exit-code change — the drain succeeded, and more completely than it would
        // have.
        if (drain.LedgerReset is not null)
        {
            Console.Error.WriteLine($"charter poll: {drain.LedgerReset}");
        }

        if (drain.DrainError is not null)
        {
            Console.Error.WriteLine(
                $"charter poll: {drain.DrainError}; the review state is unknown — not reporting 'nothing queued'.");
            return ReviewExitCodes.DrainFailed;
        }

        return drain.Annotations.Count >= 1 ? ReviewExitCodes.Drained : ReviewExitCodes.CleanEmpty;
    }

    private static async Task<SessionResolution> ResolveSessionAsync(string? input, string? sessionPath, string? url)
    {
        // --url bypasses the registry entirely (escape hatch + test seam + zero-key-at-rest path).
        if (!string.IsNullOrEmpty(url))
        {
            var client = ReviewClient.FromCapabilityUrl(url); // FormatException => RunVerb => exit 1
            return await ProbeAsync(client, expectedSourcePath: null, descriptorPath: null).ConfigureAwait(false);
        }

        var sessionsDirectory = StateDirectory.Sessions();

        // --session <path>: read an explicit descriptor file.
        if (!string.IsNullOrEmpty(sessionPath))
        {
            return await ProbeDescriptorAsync(SessionRegistry.Read(sessionPath), sessionPath).ConfigureAwait(false);
        }

        // <plan>: select the descriptor by canonical path.
        if (!string.IsNullOrEmpty(input))
        {
            var descriptorPath = SessionRegistry.PathForPlan(sessionsDirectory, input);
            return await ProbeDescriptorAsync(SessionRegistry.Read(descriptorPath), descriptorPath).ConfigureAwait(false);
        }

        // No selector: auto-select the single LIVE session.
        return await AutoSelectAsync(sessionsDirectory).ConfigureAwait(false);
    }

    private static async Task<SessionResolution> ProbeDescriptorAsync(SessionDescriptor? descriptor, string descriptorPath)
    {
        if (descriptor is null || !Uri.TryCreate(descriptor.Address, UriKind.Absolute, out var address))
        {
            return SessionResolution.None;
        }

        var client = new ReviewClient(address, descriptor.Key);
        return await ProbeAsync(client, descriptor.SourcePath, descriptorPath).ConfigureAwait(false);
    }

    // Probe one candidate. On success, return the live resolution (the caller owns disposing the client). On
    // failure, dispose the client and — when it came from a descriptor — prune the stale descriptor file.
    private static async Task<SessionResolution> ProbeAsync(
        ReviewClient client, string? expectedSourcePath, string? descriptorPath)
    {
        using var cts = new CancellationTokenSource(ProbeDeadline);
        var probe = await client.ProbeAsync(expectedSourcePath, cts.Token).ConfigureAwait(false);

        // PRUNE ONLY ON POSITIVE ABSENCE (Charter #217). This read `session is null`, which was also true when
        // the probe merely TIMED OUT — so a busy live server lost the descriptor that proved it was there, and
        // the wrong answer latched: the next poll had nothing left to find. `IsAbsent`, never `!IsLive`.
        if (probe.IsAbsent)
        {
            client.Dispose();
            if (descriptorPath is not null)
            {
                SessionRegistry.Delete(descriptorPath); // stale hint — remove it
            }

            return SessionResolution.None;
        }

        if (!probe.IsLive)
        {
            // Unknown: the descriptor STAYS. Nothing was learned, so nothing may be destroyed on the strength
            // of it.
            client.Dispose();
            return SessionResolution.Undetermined;
        }

        return new SessionResolution(client, probe.Session, Ambiguous: false);
    }

    private static async Task<SessionResolution> AutoSelectAsync(string sessionsDirectory)
    {
        var live = new List<(ReviewClient Client, PollSession Session)>();
        var undetermined = false;
        foreach (var entry in SessionRegistry.Enumerate(sessionsDirectory))
        {
            if (!Uri.TryCreate(entry.Descriptor.Address, UriKind.Absolute, out var address))
            {
                SessionRegistry.Delete(entry.Path);
                continue;
            }

            var client = new ReviewClient(address, entry.Descriptor.Key);
            using var cts = new CancellationTokenSource(ProbeDeadline);
            var probe = await client.ProbeAsync(entry.Descriptor.SourcePath, cts.Token).ConfigureAwait(false);
            if (probe.IsAbsent)
            {
                client.Dispose();
                SessionRegistry.Delete(entry.Path); // prune stale
                continue;
            }

            if (!probe.IsLive)
            {
                // Unknown (Charter #217): keep the descriptor and REMEMBER that this candidate was
                // undetermined, so an empty `live` list cannot be reported as "no session running" when one of
                // the candidates simply did not answer in time.
                client.Dispose();
                undetermined = true;
                continue;
            }

            live.Add((client, probe.Session!));
        }

        if (live.Count == 0)
        {
            // NO live session found — but "found none" and "could not tell" are different answers, and only
            // the first may be reported as absence (Charter #217).
            return undetermined ? SessionResolution.Undetermined : SessionResolution.None;
        }

        if (live.Count == 1)
        {
            return new SessionResolution(live[0].Client, live[0].Session, Ambiguous: false);
        }

        // >1 live: ambiguous. List the candidates to stderr and refuse to guess (exit no-session).
        Console.Error.WriteLine("charter poll: multiple live review sessions; pass <plan> or --url to choose one:");
        foreach (var candidate in live)
        {
            Console.Error.WriteLine($"  {candidate.Session.SourceFile}  {candidate.Session.Address}");
            candidate.Client.Dispose();
        }

        return new SessionResolution(null, null, Ambiguous: true);
    }

    // The outcome of session discovery: a live client+session, plain no-session, or an ambiguous refusal
    // (candidates already listed to stderr). Client is non-null only for the live case.
    /// <param name="Unknown">
    /// The probe could not complete, so whether a session is there is UNKNOWN (Charter #217). Distinct from
    /// <see cref="None"/>, which means the probe positively established there is none. A caller may not
    /// report "no session" on this, and may not prune the descriptor that would have proved otherwise.
    /// </param>
    private readonly record struct SessionResolution(
        ReviewClient? Client, PollSession? Session, bool Ambiguous, bool Unknown = false)
    {
        /// <summary>The probe looked and positively found nothing drainable here.</summary>
        public static SessionResolution None => new(null, null, false);

        /// <summary>The probe could not tell. NOT the same as finding nothing.</summary>
        public static SessionResolution Undetermined => new(null, null, false, Unknown: true);
    }
}
