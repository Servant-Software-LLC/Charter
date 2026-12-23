# Charter

**Visual, reviewable plans your agent drafts — and you annotate in place.**

Charter is the front door to an agentic delivery pipeline. An AI authors a rich, block-structured
plan (diagrams, tables, comparisons, code — not a wall of prose); you review it in the browser and
**comment right on the deliverable**, so every note carries the context of exactly what it points at.
Your answers fold back **into the plan file itself**, and the approved plan is then handed to
**[Guardrails]** to be broken down into an executable, verified task DAG.

> **Status:** shipping on all channels. The renderer, loopback review server, in-place annotation loop
> with answers folded back into the plan, git-mediated team review, offline export, unattended runs, the
> `charter convert` seed, and Guardrails handoff are all implemented in the binary — released via Homebrew,
> NuGet (`dotnet` tool), and native binaries.

## Why

Plain-text plans are cheap for an agent to produce and painful for a human to review: feedback
lands in chat, detached from the thing it's about. Charter makes the plan *itself* the review
surface — the agent gets to be **expressive**, and your comments stay **anchored** to the block,
row, diagram node, or line they belong to.

## Where it fits

```
Charter  →  Guardrails  →  firstmate / gnhf
```

- **Charter** (this repo) — the AI drafts the plan as blocks; you annotate and approve it in place.
- **[Guardrails]** — consumes the approved deliverable and breaks it into tasks, each with
  deterministic acceptance checks ("guardrails"), then runs the DAG to green.
- **[firstmate]** / **[gnhf]** — agent orchestrators that do the actual work under those guardrails.

> **Feeding Guardrails.** `charter handoff` flattens the approved plan to plain CommonMark that **any**
> Guardrails version breaks down — that's the supported path today. Consuming the `.charter.md` **directly**
> (blocks intact, richer signal) arrives in **Guardrails ≥ `1.0.0-preview.48`**.

## Usage

Charter is a CLI over a single plan file. An AI authors the plan as block-structured markdown — a
small, fixed block catalog (diagram, table, comparison, code/diff, question) — and drives it through
these verbs. In practice you don't type most of them: you ask your agent to *"turn this doc / PDF /
link into a plan"* and it authors the `.charter.md` for you (guided by the bundled skill), then you
review it in the browser.

- `charter convert <doc.md> -o <plan.charter.md>` — seeds a plan from a plain Markdown doc: passes
  every block through, promotes an obvious "Open Questions" / "Risks" list into question blocks, and
  stamps the format marker. The mechanical floor an agent then enriches (diagrams, comparisons, more
  questions) — the rich "any source → plan" authoring is agent-driven, not a deterministic command.
- `charter recap <range> -o <plan.charter.md> [-C <repo>] [--max-diff-lines <n>]` — the same seed from the
  other direction: a **git diff** instead of an intent, for reviewing a change that already happened. Emits
  an overview, a commit table and one per-line-annotatable diff block per file; git is read-only. Like
  `convert`, the mechanical floor an agent then enriches with the summary, grouping, diagram and questions a
  diff cannot state. It describes a **change**, not an execution run — run reporting stays Guardrails' job.
  `-C/--repo` reads a repository other than the current directory. `--max-diff-lines` caps the diff lines
  emitted per file so a large branch stays reviewable in a browser (default 400; `0` removes the cap) — and
  whatever a cap hides is always **reported**, never silently dropped.
- `charter render <plan.charter.md> -o <out.html>` — renders a plan to one portable HTML artifact.
- `charter review <plan.charter.md> [--no-open] [--keep-annotations] [--relay]` — serves the plan over the loopback
  review server (`127.0.0.1`, an ephemeral port, gated on a per-session key) and opens your browser so you
  can annotate elements, text ranges, and diagram nodes **in place**. `--no-open` serves without
  launching a browser. `--keep-annotations` restores notes Charter judged to belong to a *different*
  document at this path — when none of their anchors resolve, they are set aside and reported rather than
  shown against prose they were never written about; this is how you get them back if that call was wrong.
  A relative link to a file in the plan's directory or below opens from the page (a `.md` file renders
  read-only); `render`, `review` and `handoff` warn about local links the page cannot follow, such as `../`.
- `charter poll [<plan.charter.md>] [--apply] [--wait] [--watch [--for 45m]]` /
  `charter resolve <plan.charter.md> [--apply-stale-answers]` — drain the running review session's
  annotations and `:::question` answers, folding each answer **inline into the `.charter.md`**
  (agent-in-the-loop `poll --apply`, or `resolve` for a solo human review). The plan is a living document
  that accumulates your decisions before handoff. `--wait` runs one long-poll cycle instead of returning
  immediately; `--watch` keeps draining across cycles in **one** invocation until `--for` elapses (default
  2h), which is how an agent stays attached for a whole review round instead of being re-run per comment.
  `resolve --apply-stale-answers` writes answers whose `:::question` has since **changed shape** (title,
  mode, target or options differ); without it those are reported and left queued — never written, never
  discarded. `poll` finds the session itself through a per-user registry, so the capability key never crosses
  your command line; `--session <descriptor>` and `--url <cap-url>` are escape hatches for scripting and
  debugging.
- `charter reply <plan.charter.md> --to <comment-id> --body "…"` — the agent's half of that exchange: it
  answers a review comment **in the comment's own thread**, so accepting a note, pushing back on it, or
  asking what you meant lands beside the note itself rather than in a chat log you never see — or
  smuggled into the plan's prose. It appends to the agent's own review log: the plan is never touched
  (single-writer) and the comment is never settled, which stays your call. A reviewer with the page open
  watches the reply arrive. `--as-human` is off by default, because this verb exists for the **agent's**
  voice.
- `charter headless <plan.charter.md> [--out-dir <dir>]` — the **unattended** path, for a run with no human
  present. Writes the same offline artifact `export` does plus a forensic JSON record — the plan's hash, every
  question and whether it was answered, and an anchor→source-line map so an element in the artifact can be
  traced back to the markdown **after the fact**. Serves nothing and waits for nothing; exits **2**, not in
  error, when a human still has to decide or fix something.
- `charter export <plan.charter.md> -o <out.html>` — writes a self-contained, **offline** artifact with
  every local asset inlined as a `data:` URI — no server, no runtime, portable anywhere.
- `charter handoff <plan.charter.md> -o <out.md> [--answers <answers.json>] [--fail-if-needs-human]
  [--manifest]` — emits plain CommonMark for Guardrails, resolving each `:::question` against the optional
  `--answers` JSON file (open questions that have no answer are handed off flagged).
  `--fail-if-needs-human` is the unattended gate: it still **writes** the handoff, and exits **2** naming
  every decision nobody made — an escalation, not a refusal. `--manifest` additionally writes
  `<out-stem>.manifest.json`, a chain-of-custody record of **which inputs produced this exact output** —
  the hashes of the plan, the answers and the handoff, and where every answer came from.
- `charter verify <handoff.md>` — **read-only**: recomputes the chain-of-custody joins between a flattened
  plan and the manifest beside it (found from the handoff, not named), and cross-checks the manifest's
  questions against the ids and Answered/Open states the document actually carries. Exits **0** when every
  join holds and nothing is outstanding, **2** when a join disagreed or the manifest records
  `gate.needsHuman`, **1** when it could not answer. A CRLF rewrite and an added trailing newline are named as
  such rather than reported as tampering. **It cannot detect incorrectness** — both files are writable by the
  same party — and it says so on success as well as on failure, because a green `verify` is not evidence that
  a run was proper.
- `charter skills install [--project] [--force] [--overwrite-tracked] [--target <dir>]` — installs the three
  bundled agent skills so your agent (and Guardrails) can discover them:
  - **`charter`** — the authoring skill: how to write a `.charter.md` and drive author → review → handoff.
  - **`charter-drain`** — the agent's side of the review loop. When the review page tells you to hand a
    command to your agent (the **Send to agent** button), this is the skill that picks the round up, drains
    your notes and answers, and keeps listening until you are done. You never run it yourself.
  - **`charter-format`** — the normative block catalog and `:::question` schema, cited by the authoring
    skill to *write* blocks and by Guardrails plan-breakdown to *interpret* them.

  `--target` installs into an explicit directory. `--force` overwrites an existing copy; it refuses to clobber
  git-tracked skill source that has uncommitted changes unless you add `--overwrite-tracked`. If the target
  turns out to be inside a git working tree — `~/.claude/skills` symlinked into a dotfiles repo, say — it says
  so and prints the ignore rules to paste, because these copies are version-stamped and a committed one goes
  stale. It never edits ignore rules itself, and never says anything under `--project`, where landing in the
  repository is the whole point.
- `charter sessions [--prune] [--stop-all]` — lists the review servers running on this machine, with the
  plan each is serving. A review server is easy to start and easy to walk away from; this is how you find
  one you have forgotten (and why `dotnet tool update` sometimes reports the binary is in use).
- `charter relay login <url> | status | logout` — attaches this machine to a **review relay you run
  yourself**, so that `charter review <plan> --relay` also makes that one review reachable from another
  device, such as a phone. Optional, and off unless you ask: see
  [Reviewing from another device](#reviewing-from-another-device).
- `charter --version` — prints the version.

A typical author → review → handoff pass:

```bash
# 1. Review the plan: serves it locally and opens the browser to annotate in place
charter review plan.charter.md

# 2. Export a portable, offline copy of the reviewed deliverable
charter export plan.charter.md -o plan.html

# 3. Hand the approved plan off to Guardrails as plain CommonMark
charter handoff plan.charter.md -o plan.md --answers answers.json
```

If you're driving Charter from an agent, a bundled usage skill lives at `skills/charter/`.

## Reviewing from another device

`charter review` serves on `127.0.0.1`, so only a browser on the same machine can open it. When the reviewer
is somewhere else — on a phone, while an agent at home does the writing — a **relay** gives that one review
a public address. **Nothing about this is required**, and nothing changes for anyone who does not use it:

- A plain `charter review` behaves exactly as before: loopback only, no outbound connection, no sign-in.
- Charter ships with **no relay address**. A relay exists for you only after you run
  `charter relay login <url>` against one you operate.
- `--relay` with no relay attached is an error that says how to attach one. It never falls back silently.

How it works: the relay is a small always-on service (`src/Charter.Relay`, published as a container image)
that you run on a server of your own. `charter review <plan> --relay` opens one **outbound** connection to
it and prints a second line with the public URL:

```
Charter review server ready: http://127.0.0.1:53211/?key=…
Charter review relay ready: https://charter.example.com/r/3f9c…/
```

The reviewer opens the second URL, signs in to the relay, and annotates as usual. The agent keeps draining
with `charter poll` over loopback and never knows the relay exists.

On a phone the page has its own layout. **Tap a block to comment on it**; the note box and the notes list open
as sheets from the bottom of the screen, wide tables scroll sideways in place, and a wide diagram has an
**Expand** button that opens it at readable size. Press **Send to agent** when you are done with a round: it
stays available even when a listening agent has already picked up every note you saved.

What it does and does not expose:

- The review server still binds loopback only. The authoring machine accepts no inbound connection.
- The public URL carries **no capability key**, and the key never leaves the authoring machine. What
  protects a relayed review is the relay's sign-in (GitHub, against an allow-list of logins).
- **Plan text passes through the relay in memory.** It is never written to disk there, and the relay logs
  only the method, path, status and timing of each request. If a plan must not leave your machine, do not
  relay it.
- The link is stable for a plan, and works only while that plan's `charter review` is running. Otherwise
  the relay shows a page saying the authoring session is offline.

Attach a machine once with `charter relay login https://charter.example.com`: it prints a short code that
you approve in a browser where you are signed in to the relay, so no token is typed or pasted.
`charter relay status` checks it, and `charter relay logout` removes it.

## Still ahead

A capability is deliberately **out of v1**, tracked as its own issue so it outlives the plan:

- **Telemetry** — v1 ships **none**: zero analytics dependency, zero data egress. Any future
  telemetry would be strictly opt-in and vendor-neutral, never Lavish's default-on model.

### Settled — not building these

Two things that were on the list above and **won't be built**, because the answer turned out to be
something Charter already has. Unlike "Still ahead", these bullets name shipped verbs on purpose: the
shipped capability *is* the reason:

- **Hosted share / publish** — *git is the share.* A plan and its per-author review logs are committed
  files: a teammate pulls the commit and sees the rendered plan with everyone's comments folded in.
  Hosting would also cut against loopback-only and zero-egress. For someone outside the repo,
  `charter export` produces a genuinely self-contained offline artifact.
  The optional [relay](#reviewing-from-another-device) does not reopen this: it stores nothing and shares
  nothing. It forwards one owner's own review to that owner's other device, and only when asked to.
- **Review rounds / diff between rounds** — *git supplies rounds.* A round is a commit, the diff is
  `git diff`, and every review record carries the plan hash it was written against.

## Install

Charter ships as a single self-contained native binary (no .NET runtime required) and as a `dotnet`
tool.

**Homebrew** (macOS / Linux):

```bash
brew install servant-software-llc/tap/charter
```

**`dotnet` tool** (any OS with .NET 10+):

```bash
dotnet tool install --global ServantSoftware.Charter
```

**Direct download** — grab the binary for your platform from the
[latest release](https://github.com/Servant-Software-LLC/Charter/releases/latest), extract, and run
`charter --version`.

> **macOS:** `brew install` and `dotnet tool install` need no extra steps — Gatekeeper's notarization
> check keys off the `com.apple.quarantine` attribute, which package managers don't set. Only a binary
> you download **in a browser** is quarantined. Clear it after extracting:
>
> ```sh
> xattr -dr com.apple.quarantine ./charter
> ```
>
> macOS 15 removed the Control-click → Open bypass; the GUI route is now System Settings → Privacy &
> Security → "Open Anyway". The binaries carry an ad-hoc signature (which is what Apple Silicon
> requires to run them at all) but are not Developer ID signed or notarized.

## Build from source

Requires the **.NET 10 SDK** ([download](https://dotnet.microsoft.com/download/dotnet/10.0)) — and
nothing else. A .NET 10 SDK carries the .NET 10 runtime, so the same install covers building,
testing, and running the tool.

```bash
dotnet build Charter.sln -c Release
dotnet test  Charter.sln -c Release
dotnet run   --project src/Charter.Cli -- --version
```

The headless-browser tests drive Chromium via Playwright. Without it they **skip** rather than
fail, so a run can look green while covering nothing — a complete run is **759 passed, 0 skipped**:

```bash
pwsh tests/Charter.Browser.Tests/bin/Release/net10.0/playwright.ps1 install chromium
```

## Acknowledgements — the prior art this combines

Charter is a deliberate **synthesis of two existing ideas**, reimplemented in C#/.NET with
Guardrails-style engineering and distribution. Full credit to both:

- **[Lavish (lavish-axi)]** by Kun Chen — the model Charter follows *in principle and function*: a
  CLI + local server that opens an agent-generated artifact in the browser and lets a human
  annotate elements, text ranges, and diagram nodes, shipping those annotations back to the agent
  over a feedback loop. Charter reimplements that **comment-in-place review loop**.
- **[Agent-Native Plans (`visual-plan`)]** by Builder.io — the model for **authoring a plan as
  structured MDX blocks** rather than raw HTML or plain prose. Charter adopts that block-based
  authoring surface.

Charter's own contribution is combining the two — Lavish's in-place review loop **and**
visual-plan's MDX block authoring — as an independent, C#-native tool that feeds Guardrails.

## License

MIT © Servant Software LLC. See [LICENSE](LICENSE).

[Guardrails]: https://github.com/Servant-Software-LLC/Guardrails
[firstmate]: https://github.com/kunchenguid/firstmate
[gnhf]: https://github.com/kunchenguid/gnhf
[Lavish (lavish-axi)]: https://github.com/kunchenguid/lavish-axi
[Agent-Native Plans (`visual-plan`)]: https://github.com/BuilderIO/skills/tree/main/skills/visual-plan
