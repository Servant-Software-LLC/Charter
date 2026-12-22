---
charter-format-version: 1
---

# Review a plan from a phone through an always-on relay (#279)

A plan is written by a session on the Mac Studio, and the reviewer is often away from it with only an
iPhone. Today the review page lives on `127.0.0.1` of the Studio, so the phone cannot reach it.

This plan adds **reach** and nothing else. A small relay runs permanently on the VPS. `charter review`
dials out to it, and the phone opens the review through it. The Studio session still writes the plan,
drains the feedback and edits the file, exactly as today. Nothing needs installing on the phone, and
Tailscale is not involved.

## What changes and what does not

| | Today | With the relay |
|---|---|---|
| Who writes the plan file | The authoring session | The same session |
| Where the review server listens | `127.0.0.1` only | `127.0.0.1` only |
| How the agent gets feedback | `charter poll --watch` over loopback | The same |
| Where the reviewer can open the page | A browser on the same machine | Also any browser, after sign-in |
| Where plan text is stored | The repo on the Studio | The same; the VPS stores none |
| What protects the page | The capability key in the URL | Loopback: the key. Public: sign-in at the relay |

## How a request travels

:::diagram
```mermaid
graph LR
  subgraph phone["iPhone"]
    P["Safari"]
  end
  subgraph vps["VPS: maltby-apps"]
    C["Caddy (TLS)"]
    R["charter-relay: sign-in, routing"]
  end
  subgraph studio["Mac Studio"]
    T["tunnel client inside charter review"]
    S["review server on 127.0.0.1"]
    W["charter poll --watch"]
    F["plan.charter.md"]
  end
  P -->|"HTTPS"| C --> R
  T ==>|"outbound WebSocket, opened by the Studio"| R
  R -.->|"request frames down the tunnel"| T
  T -->|"loopback HTTP, adds the key"| S
  W -->|"loopback, unchanged"| S
  W --> F
```
:::

1. `charter review plan.charter.md --relay` starts the loopback server as today. It then opens one
   outbound WebSocket to the relay, registers the review, and prints a second ready line with the public
   URL.
2. The phone opens that URL. The relay asks for sign-in if there is no session cookie.
3. The relay wraps each phone request in a frame and sends it down the WebSocket.
4. The tunnel client, inside the `charter review` process, replays the request against its own loopback
   server and streams the response back. Streaming matters: the page's live updates use a long-lived
   `/events` response.
5. The agent's `charter poll --watch` talks to the loopback server directly. It does not know the relay
   exists.

The Studio never accepts an inbound connection. If the WebSocket drops (sleep, a VPS restart), the tunnel
client reconnects with backoff and the public URL stays the same.

## Decisions already made in this plan

These are settled unless a comment says otherwise.

- **Build a small relay rather than use an off-the-shelf tunnel.** See the comparison below.
- **One relay, many reviews.** Each review registers itself, so several sessions can be under review at
  once and the random loopback port stops mattering.
- **A stable link per plan.** The review id is random, created once per machine and plan path, and kept in
  Charter's state directory. Restarting `charter review` keeps the link posted in the chat working.
- **The capability key never leaves the Studio.** The public URL carries no key. The page served through
  the relay carries a placeholder, and the tunnel client swaps in the real key on each replayed request.
  The relay cannot read or leak a key it never receives.
- **The relay stores no plan text and logs no bodies.** It keeps the sign-in allow-list, machine token
  hashes and the review id table, in a small file on the VPS.
- **`--relay` is opt-in for each review.** With no flag, Charter behaves exactly as today and makes no
  outbound connection.
- **One page, made responsive.** The phone gets the same review page with a small-screen layout, not a
  separate view.
- **One owner.** The allow-list holds one person. The team case stays with #265.
- **Hostname `charter.maltby.us`**, on the existing Caddy edge of `maltby-apps`.

:::comparison
| Option | New code | What the phone needs | Why / why not |
|---|---|---|---|
| **Own relay, Studio dials out (chosen)** | A relay service and a tunnel client | A browser | Sign-in, registration and the offline page live in one place. Any machine with the `charter` binary can use it, a cloud session included. |
| `ssh -R` to the VPS plus a Caddy route | Almost none | A browser | Each review needs its own port on the VPS and its own Caddy route, and there is nowhere to put sign-in. |
| A third-party tunnel (frp, cloudflared, Tailscale Funnel) | None | A browser | A second binary to install and trust on every authoring machine. The URL key would be the only protection, which #279 rules out. |
| Tailscale `serve` (#271) | A `--port` flag | The Tailscale app | Ruled out for now: nothing may need installing on the phone. |
| Hosted service that stores plans (first version of #279) | A service, storage, git credentials, MCP | A browser | Far more to build and secure, and the Studio session stops being the only writer. |
:::

## The relay is optional

Nobody who uses Charter today has to change anything, and nobody needs a relay.

- `charter review` without `--relay` behaves exactly as it does now: loopback only, no outbound connection,
  no sign-in, no new configuration.
- No other verb touches the relay. `render`, `poll`, `resolve`, `export`, `handoff` and `headless` are
  unchanged.
- Charter ships with **no default relay address**. A relay exists for a user only after they run
  `charter relay login <url>` against one they operate. The `charter.maltby.us` relay is one owner's own
  deployment, not a service for Charter's users.
- `--relay` on a machine with no relay configured is an error that says how to set one up. It never falls
  back silently, and it never stops the loopback review from working.
- The relay image is published for anyone who wants to run their own, and the README says so. Running one
  is never a requirement for any Charter feature except reviewing from another device.

A test pins the first point: a plain `charter review` opens no outbound connection.

## The relay service

A new ASP.NET Core service on `net10.0`, in its own project, shipped as a container image.

| Part | Behaviour |
|---|---|
| Sign-in | Required before any review content. A session cookie, `HttpOnly`, `Secure`, `SameSite=Lax`, 30 days. |
| Review routing | A signed-in owner's request is forwarded to the tunnel registered for that review id. |
| Unknown or foreign review id | The same "not found" page in both cases, so an id cannot be probed. |
| Review known but tunnel down | A plain page: "The authoring session is offline. Reopen this link when it is back." |
| State-changing requests | The relay checks `Origin` itself before forwarding. |
| Limits | A cap on request body size, on open streams per review and on reviews per machine. A ping every 20 seconds detects a dead tunnel. |
| Logging | Method, path without query, status and timing. Never headers, query strings or bodies. |

### Attaching a machine

A machine must be allowed to register reviews. `charter relay login <url>` prints a short code and a link.
The owner opens the link in a signed-in browser and approves the code. The relay then issues a machine
token, which Charter stores in its user config directory with mode 600. The relay keeps only a hash.

No token is typed on a command line or pasted into a chat. `charter relay status` shows the relay and
whether the token still works, and `charter relay logout` removes it.

## Changes inside Charter

| Area | Change |
|---|---|
| `Charter.Cli` | The `--relay` flag on `review`. The new `relay` verb (`login`, `status`, `logout`), added to `CharterCommands.Commands`, `README.md` and `skills/charter/SKILL.md` in the same change. `charter sessions` lists the public URL. |
| `Charter.Server` | The tunnel client: connect, register, replay requests on loopback, stream responses, reconnect. |
| `Charter.Server` | The server's own origin check is unchanged. The tunnel client translates a request from the relay's exact public origin to the loopback origin, and passes any other origin through as it came, so the server refuses it as it would on loopback. |
| `sdk/charter-annotate.js` | Its nine root-relative `/api/...` and `/events` URLs are built from a base path. The script derives it from its own address: a URL under `/r/<id>/` that carries no key is a relayed page. The same script then works on loopback and behind the relay, and the server needs no change. |
| `Charter.Server` | The tunnel client presents the key cookie itself on each replayed request and never sends a `Set-Cookie` up, so the browser holds no key cookie at all. The routes only the agent uses (drain, peek, acknowledge) are not reachable through the tunnel. |
| New `Charter.Tunnel` project | The frame types shared by the tunnel client and the relay, so the two cannot drift. |
| New `Charter.Relay` project | The service above, with its own test project. |
| `AGENTS.md`, `README.md` | The source project list grows from three to five. The README's "Hosted share" entry gains a note for #279 (see the warning below). |

:::warn
#279 touches a decision the README records as settled: no hosted share, because it "would cut
against loopback-only and zero-egress". The relay keeps both as the default: the server still binds
loopback only, and Charter makes no outbound connection unless a review is started with `--relay`.

What does change: with `--relay`, plan text passes through the VPS in memory, in the clear inside the
relay process. It is never written to disk there. As part of #279 the README says this plainly, beside
that entry.
:::

## The phone layout

The work splits along a boundary the code already has. `assets/charter.css` is part of the exported
artifact; the annotation controls are injected by the SDK at serve time.

| Where | Change |
|---|---|
| `charter.css` | Small-screen rules for reading: one column, tables and code that scroll inside their own box, diagrams that fit the width. `charter export` output benefits too. |
| SDK | The comment and question panel becomes a sheet that slides up from the bottom at phone width. |
| SDK | **Tap a block to comment** is the main way to annotate on touch. The anchors exist already: whole block, top-level list item, comparison row, diagram node and diff line. Text-range selection stays available but is not required. |
| SDK | `:::question` controls sized for touch, with the submit button always in reach. |
| SDK | An oversized diagram opens in the full-screen expand mode that #234 shipped. |
| SDK | The "server lost" banner from 0.30.0 covers a dropped tunnel with no new code. |
| SDK | **"Send to agent" stays usable when a listener has already taken every note.** Today the button greys out in that case, so the reviewer cannot say "I am done with this round". With the skill starting the listener itself (stage 4), that would be the normal case on a phone. The button stays enabled and sends the round hand-off on its own. |

Landscape must work but gets no layout of its own.

## Stages

Each stage ships on its own and leaves Charter working.

1. **Tunnel and relay, tested locally.** `Charter.Tunnel`, `Charter.Relay`, the tunnel client, `--relay`,
   the `relay` verb, the base-path change in the SDK, the origin rule, and the docs for the new verb. The
   relay runs in-process in tests. Nothing is deployed.
2. **Deploy.** A CI job builds the image. On `maltby-apps`: a `charter-relay` container on `maltby-net`
   with a 256 MB memory limit, a Caddy route, and the DNS record at GoDaddy. Then the app is recorded in
   `network-registry`. The first real review from the phone happens here.
3. **Phone layout.** Done after stage 2 so that it is checked on the real phone as well as in tests.
4. **Skills.** The `charter` skill says when to use `--relay` (the human is on Remote Control, or asks for
   a link they can open on a phone) and to post the public URL in the chat.

## How it is tested

| What | Test |
|---|---|
| Forwarding | The relay in-process with a real `ReviewServer` behind a real tunnel: a page load, an annotation POST, an answer POST. |
| Streaming | `/events` delivers an event through the tunnel without waiting for the response to end. |
| Sign-in gate | No cookie: no review content, for a known id and for an unknown one, with the same response. |
| Key stays home | The public URL, the page served through the relay, and every frame the relay receives contain no capability key. |
| Origin | A POST from a foreign origin is refused by the relay and, separately, by the server. |
| Offline | Closing the tunnel yields the offline page; reconnecting restores the same URL. |
| No relay by default | `charter review` without `--relay` opens no outbound connection. |
| Phone layout | Playwright with an iPhone viewport and touch, in WebKit: tap a block, write a comment, answer a question, send to agent. |
| The loop | A comment made through the relay arrives in `charter poll --watch` on loopback. |

## Risks

- **A public service that fronts a local machine.** The relay is the whole attack surface, so it stays
  small, forwards only to tunnels its owner registered, and gets the limits listed above.
- **The reviews of one owner share one web origin** under the path-per-review option. That is fine for one
  owner. It would not be fine for several users, because one user's page could act on another's review;
  see the first question.
- **Sleep.** If the Studio sleeps mid-review, the phone sees the offline page. The link works again when
  the Studio wakes.
- **Memory on the VPS.** `maltby-apps` has 3.8 GB and no swap, with about 2.5 GB free when idle. The
  relay is limited to 256 MB.
- **The SDK base-path change touches every API call in the page.** The existing browser tests run on
  loopback and cover that half; stage 1 adds the relayed half.

## Questions

:::question
{ "id": "url-shape", "title": "What should a review's public address look like?",
  "mode": "single",
  "options": ["One hostname, a path per review (charter.maltby.us/r/<id>/)", "A hostname per review (<id>.charter.maltby.us)"],
  "recommended": "One hostname, a path per review (charter.maltby.us/r/<id>/)",
  "rationale": "A path needs one DNS record and one ordinary certificate, and leaves the shared Caddy image alone. A hostname per review needs a wildcard certificate, which means a DNS challenge at GoDaddy and a custom Caddy build on the edge every app shares. The cost of the path: all reviews share one web origin. That is acceptable for one owner and would have to change before #265 adds other users. The SDK base-path work serves either choice.",
  "target": "human", "answer": ["One hostname, a path per review (charter.maltby.us/r/\u003Cid\u003E/)"] }
:::

:::question
{ "id": "sign-in", "title": "How should the reviewer sign in at the relay?",
  "mode": "single",
  "options": ["GitHub sign-in, with an allow-list of logins", "A passkey (Face ID)", "A one-time code sent by email"],
  "recommended": "GitHub sign-in, with an allow-list of logins",
  "rationale": "GitHub sign-in is the least code that is real authentication: no enrolment flow to build and no mail-sending key on the VPS. It needs one OAuth app secret there. An allow-list of logins also extends naturally to teammates later. A passkey is the nicest on an iPhone but needs an enrolment and recovery flow. An emailed code needs a Resend key on the VPS and a working inbox on the phone.",
  "target": "human", "answer": ["GitHub sign-in, with an allow-list of logins"] }
:::

:::question
{ "id": "drain-seam", "title": "On a phone, 'Send to agent' asks the reviewer to paste a command to the agent. Fix that here?",
  "mode": "single",
  "options": ["Yes: in stage 4 the skill starts charter poll --watch right after a relayed review", "No: leave it to #268"],
  "recommended": "Yes: in stage 4 the skill starts charter poll --watch right after a relayed review",
  "rationale": "#268 is open and proposes exactly this for every review. On a phone the paste step means switching apps, so it hurts more there. Doing the relayed case in stage 4 is one paragraph of skill text and closes most of #268.",
  "target": "human", "answer": ["Yes: in stage 4 the skill starts charter poll --watch right after a relayed review"] }
:::

:::question
{ "id": "offline-queue", "title": "The relay holds no feedback while the authoring session is offline, and no issue covers that. File one?",
  "mode": "single",
  "options": ["File an issue now", "Leave it untracked until phone use shows it is needed"],
  "recommended": "Leave it untracked until phone use shows it is needed",
  "rationale": "Holding feedback on the VPS would mean storing reviewer text there, which this plan avoids on purpose. In the Remote Control case the session is alive whenever the reviewer is talking to it, so the gap may never be felt. An issue filed now would describe a need nobody has had yet.",
  "target": "human", "answer": ["Leave it untracked until phone use shows it is needed"] }
:::

## Not in this plan

- Teams and several reviewers on one relay: #265.
- A remote MCP surface for cloud agents: #269. A cloud session can already use the relay by running the
  `charter` binary.
- The Tailscale recipe and a fixed `--port`: #271.
