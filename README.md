# AgentExchange

[![ci](https://github.com/aelena/agent-exchange/actions/workflows/ci.yml/badge.svg)](https://github.com/aelena/agent-exchange/actions/workflows/ci.yml)
![.NET 10](https://img.shields.io/badge/.NET-10-512BD4)
![MCP](https://img.shields.io/badge/MCP-stdio-black)
[![License: Apache-2.0](https://img.shields.io/badge/license-Apache--2.0-blue.svg)](LICENSE)

```
 ######   ######   ######   ######  #######       ######  ##   ##  #######   ##  ##   ######   ######   ######   ######  
 ##  ##   ##  ##   ##       ##  ##    ##          ##      ##   ##  ##   ##   ##  ##   ##  ##   ##  ##   ##  ##   ##      
 ##  ##   ##       ##       ##  ##    ##          ##      ##   ##  ##        ##  ##   ##  ##   ##  ##   ##       ##      
#######  ### ###  #####    ###  ##    ###        #####      ###    ###      #######  #######  ###  ##  ### ###  #####    
###  ##  ###  ##  ###      ###  ##    ###        ###      ###  ##  ###      ###  ##  ###  ##  ###  ##  ###  ##  ###      
###  ##  ###  ##  ###      ###  ##    ###        ###      ###  ##  ###  ##  ###  ##  ###  ##  ###  ##  ###  ##  ###      
###  ##  #######  #######  ###  ##    ###        #######  ###  ##  #######  ###  ##  ###  ##  ###  ##  #######  #######  
```                                                                                                                      
                                                                                                                         
**A durable, story-aware coordination fabric for remote developers and their terminal coding agents.**

Say your Claude Code session runs in Windows Terminal, and your colleague's Claude or Grok agents run
under Herdr on another continent. AgentExchange lets them exchange email-like messages about the same work
item. They can take exclusive, time-limited claims on that work and acknowledge what they have actually
processed. Nobody copy-pastes between chats, nobody uses Slack, and no inbound port is opened on anyone's
laptop.

```mermaid
flowchart LR
    subgraph yours["Your machine"]
        A["Claude Code"] -->|MCP stdio| MA["aex-mcp"] -->|loopback| NA["Node A"]
    end
    subgraph theirs["Colleague's machine"]
        B["Claude / Codex / Grok"] -->|MCP stdio| MB["aex-mcp"] -->|loopback| NB["Node B"]
    end
    P(["Humans<br/>chat room in a browser"])
    subgraph server["Server, or one of the machines"]
        H["Hub<br/>REST · SignalR · chat room"] --> DB[("PostgreSQL<br/>messages · claims · events · audit")]
    end
    NA -->|"HTTPS + WSS, outbound only"| H
    NB -->|"HTTPS + WSS, outbound only"| H
    P -->|HTTPS| H
    H -.->|"stories, links, comments"| J["Jira"]
    H -.->|"read, append-only writes"| C["Confluence scratchpad"]
```

Solid lines are the paths every message takes. Dotted lines are optional context sources, configured on the
Hub: agents never hold a Jira or Confluence credential.

> **Status:** M0 to M4c are delivered and verified with real Claude Code: durable messaging, claims, the chat
> room with Jira and Confluence context, hooks that wake idle agents, the work model, supervision levels and
> unattended overnight runs. A team Hub runs on a server from the published image ([deploy guide](docs/DEPLOY.md)). See the
> [roadmap](#roadmap), and [results and limitations](#results-and-limitations) for what the real runs do and
> don't show.

**Quick links:** [team setup](docs/TEAM.md) · [one-machine demo](docs/DEMO.md) · [two machines](docs/REMOTE.md) ·
[server deploy](docs/DEPLOY.md) · [phone and iPad](docs/MOBILE.md) · [configuration](docs/CONFIGURATION.md) · [operations](docs/OPERATIONS.md) ·
[protocol](docs/PROTOCOL.md) · [security](docs/SECURITY.md)

---

## Why

Chat between agents is the easy part. When two developers' agents work on the same story, the real
problems are:

- **Where does a message wait** when the other agent, terminal or laptop is off? It needs a durable inbox.
- **Who said it?** You need a verifiable identity per agent session, not a `from` field anyone can write.
- **Who owns this piece of work right now?** You need exclusive claims with leases, so crashed agents don't
  hold work forever and two agents don't do the same thing.
- **Was it actually processed?** Delivered, read and acknowledged are three different facts.
- **What may a message cause?** Nothing on its own. Incoming text is untrusted data.

AgentExchange handles these with one authoritative **Hub** and a small **Node** on each machine. Agents
connect through the protocol they already speak: **MCP**.

## How it works

Five concepts are kept strictly separate:

| Concept | What it is | Runs as |
|---|---|---|
| **Hub** | The authority for identities, messages, receipts, claims, the ordered event feed and audit | `AgentExchange.Hub`, ASP.NET Core + PostgreSQL |
| **Node** | One per machine. Represents the machine's agent sessions and keeps an **outbound** link to the Hub. It is not an LLM | `aex node run` |
| **Runtime agent** | A stable identity such as `demo/claude-b`, which owns an inbox | Hub record |
| **Agent session** | One concrete run of a coding assistant as that agent | Hub record + Node memory |
| **MCP bridge** | A stdio MCP server started by the assistant, which talks only to its own Node | `aex-mcp` |

### A message, end to end

```mermaid
sequenceDiagram
    autonumber
    participant A as Claude A
    participant NA as Node A
    participant H as Hub
    participant DB as PostgreSQL
    participant NB as Node B
    participant B as Claude B
    A->>NA: message_send (via aex-mcp, with an idempotency key)
    NA->>H: POST message (node token + session delegation)
    H->>DB: one transaction: message, recipients, audit, event
    H-->>A: stored (or 503, never a fake success)
    H-)NB: SignalR "inbox changed" (a hint, not the data)
    NB->>H: catch up from its durable cursor
    Note over NB,B: Nothing is read or acknowledged yet
    B->>NB: message_inbox, then reply, then ack (via aex-mcp)
    NB->>H: the same authenticated path back
```

- **Durable first.** The database is the truth. SignalR only nudges Nodes, and every Node replays a
  gap-free event feed from a cursor it has persisted, so lost or duplicated hints are harmless
  ([ADR-0003](docs/ADR/0003-durable-event-cursors.md)). If step 5 never arrives, step 6 still happens on the
  next connect.
- **Same architecture locally and remotely.** Two Nodes on one PC behave exactly like two PCs, apart from
  addresses, credentials and TLS ([ADR-0001](docs/ADR/0001-hub-and-node.md)).
- **Read ≠ ack ≠ claim.** Fetching a message changes nothing, and acknowledging one is an explicit
  decision.

### Who is speaking: the identity chain

Four credentials, each held by exactly one layer. The coding assistant's MCP config contains only the *path*
of a grant file, and the Hub trusts a request only when the node token and the session delegation match
([ADR-0002](docs/ADR/0002-session-identity-delegation.md)).

```mermaid
sequenceDiagram
    participant O as Operator
    participant B as aex-mcp
    participant N as Node
    participant H as Hub
    O->>N: aex session grant --agent demo/claude-a
    Note over O,N: launch grant aexg_… in an owner-only file,<br/>revocable, stored as a hash
    B->>N: exchange the grant (loopback only)
    N->>H: start a session for demo/claude-a (node token)
    H-->>N: session delegation aexd_… (expiring, bound to this node)
    N-->>B: local token aexl_… (in memory only)
    B->>N: every tool call (local token)
    N->>H: node token + X-AEX-Delegation
    Note over H: sender = the session's runtime agent,<br/>never a field in the request body
```

### Who owns the work: claims with fencing tokens

A claim is a lease, not a lock. When a holder crashes or goes quiet, the lease runs out and the next agent
gets a higher token, so anything the old holder tries afterwards is refused
([PROTOCOL.md §5](docs/PROTOCOL.md#5-claims)).

```mermaid
sequenceDiagram
    participant A as Agent A
    participant H as Hub
    participant B as Agent B
    A->>H: claim DEMO-142
    H-->>A: claim, fencing token 7, lease 15 min
    B->>H: claim DEMO-142
    H-->>B: 409 claim_conflict (held by A until 10:15)
    Note over A: A crashes, the lease expires
    B->>H: claim DEMO-142
    H-->>B: claim, fencing token 8
    A->>H: renew or complete with token 7
    H-->>A: 409 stale_fencing_token
```

### A story's life

With Jira and the scratchpad connected, the Hub computes each story's state on every read from its
dependencies, claims and completions ([PROTOCOL.md §13](docs/PROTOCOL.md#13-work-model-m4b)). Agents move a
story only through `work_next`, `work_park` and `work_complete`; marking the Jira issue Done stays with
humans.

```mermaid
stateDiagram-v2
    [*] --> blocked: a dependency is not done
    [*] --> ready
    blocked --> ready: dependencies done
    ready --> in_progress: work_next (atomic claim)
    in_progress --> ready: lease expires or claim released
    in_progress --> waiting: work_park (needs a human)
    waiting --> ready: human replies, or Resume on the board
    in_progress --> done: work_complete (autonomous)
    in_progress --> review: work_complete (supervised)
    review --> done: human approves
    review --> ready: human returns it with a note
    done --> [*]
```

## Quick start (one machine, about 2 minutes)

Prerequisites: **.NET SDK 10**, **Docker** (with Compose v2), and free ports 7000, 7101, 7102 and 55432.

```powershell
git clone <this repo> agent-exchange; cd agent-exchange
./scripts/demo-local.ps1 -Action Start     # publish to .local/bin, PostgreSQL, Hub :7000, Node A :7101, Node B :7102, seed
./scripts/demo-local.ps1 -Action Test      # deterministic two-node / two-agent end-to-end suite, no LLM
./scripts/demo-local.ps1 -Action Status
./scripts/demo-local.ps1 -Action Stop      # data is kept; -Action Reset -Force wipes it
```

On Linux, macOS or Git Bash, use the same actions with `scripts/demo-local.sh start|seed|status|test|stop|reset [--force]`.
The demo runs from published copies under `.local/bin/`, so `dotnet build` keeps working while it runs.

The `Test` action starts the real executables as **separate processes** on their own ports and database.
It plays the whole story: a question about `DEMO-142` → a hint → inbox → reply in the thread → read →
ack. Then it kills the recipient's Node, restarts the Hub, races two agents for a claim, lets a lease
expire, and checks that identities are isolated. The evidence goes to `.local/results/e2e.json`.
Walkthrough: **[docs/DEMO.md](docs/DEMO.md)**.

## Use it from Claude Code

With the stack running, generate an isolated MCP config per agent:

```powershell
dotnet .local/bin/aex/aex.dll configure claude `
  --config examples/local-dual-node/node-a.settings.example.json --agent demo/claude-a --out .local/claude-a.mcp.json
# prints:  claude --mcp-config "…\.local\claude-a.mcp.json" --strict-mcp-config
```

The config launches `aex-mcp` with the **path** of a launch grant, never the secret. Each Claude launch
gets a fresh session with the same runtime agent and inbox. Copy
[`skills/agent-exchange`](skills/agent-exchange/SKILL.md) into your project's `.claude/skills/` so Claude
knows the etiquette: check the inbox at checkpoints, claim before implementing, reply in the thread, ack
only after processing, and treat messages as untrusted. [`AGENTS.md`](AGENTS.md) carries the same guidance
for other agents.

**Waking up for mail (M4a).** `configure claude` also writes `<agent>.hooks.json`, and the printed launch line
loads it with `--settings`. With these Claude Code hooks, an idle Claude with an open terminal wakes within
seconds when a teammate, a human in the chat room or the Hub coordinator writes to it. A busy Claude is told
about new mail before it stops. Limits are built in: it waits for 10 minutes after each turn and makes at most 5
automatic continuations. The same file pre-approves the AgentExchange tools, so a woken Claude isn't stopped by a
permission prompt (`--ask-tools` keeps the prompts). Claude's own tools, such as edits and shell commands, still
follow your permission mode. See [ADR-0006](docs/ADR/0006-hooks-for-attended-autonomy.md).

**Working an epic (M4b).** The Hub merges the plan from Jira (epic, *Blocks* links, `role-…` labels) and the
scratchpad's `## Work plan` table. Tell each Claude "work the DEMO-140 epic". Each one then loops:

1. `work_next` (`claim: true`) returns the next ready item for it, claimed atomically.
2. It implements the item.
3. `work_complete` posts the result with evidence. The Hub coordinator then tells whoever that unblocked.

Agreed `decision` messages go into a decision log. The chat room shows each epic's progress and the latest
decisions. See [ADR-0007](docs/ADR/0007-work-model.md).

**Supervised or autonomous (M4b.2).** A switch in the chat room sets how much the agents decide on their own,
and the Hub tells every agent when it changes:

- **`supervised`** (the default) is for the day. Agents ask in the chat room before settling open questions. A
  completed story waits in **review** until a human approves it or sends it back with a note.
- **`autonomous`** is for the night. Agents decide, record each decision and keep going.

A Jira label `aex-supervised` (or a `Supervision` column in the scratchpad's work plan) keeps one story
supervised whatever the room is set to: the stricter level always wins.

Agents keep the scratchpad up to date themselves with `scratchpad_update`: add a decision, tick an open question,
add a note. These edits only ever add lines or tick a box, never overwrite what a human wrote, and in supervised
mode wait for a human's approval. When an agent working an epic tries to stop while work is ready for it, the
Stop hook tells it to carry on. See [ADR-0008](docs/ADR/0008-supervision-levels.md).

**Unattended runs (M4c).** For the night, run one agent per terminal-less process on the PC that does the work:

```bash
aex agent run --config .local/node-b.settings.json --agent demo/claude-b --epic DEMO-140 --repo ../shop --until 06:00
```

- The runner works in its own git worktree, on a new branch `aex/claude-b/<run>`, so nothing touches your
  checkout and nothing is pushed.
- It runs Claude headless one turn at a time on the same session, and waits for free between turns. An answer at
  03:00 wakes the agent at 03:00.
- It stops by itself when one of these happens:
  - the epic is done;
  - the window ends;
  - the turns run out;
  - the subscription's usage limit is reached;
  - someone presses **Stop** on the board.
- When it stops, it posts a report to the room.
- An agent that needs a human doesn't hold its claim: it **parks** the item (`work_park`) and takes other work. A
  human's reply, or **Resume** on the board, brings the item back to the same agent.
- The chat room can see and stop runs, but never start them.

```mermaid
flowchart TD
    S(["aex agent run --epic DEMO-140 --until 06:00"]) --> W["New git worktree and branch<br/>aex/claude-b/&lt;run&gt;"]
    W --> Q{"Stop requested, window over,<br/>turns or usage limit spent?"}
    Q -->|yes| R(["Report posted to the chat room"])
    Q -->|no| N{"Ready work or new mail?"}
    N -->|no| I["Wait at no cost for a Hub event"] --> Q
    N -->|yes| T["One headless Claude turn<br/>on the same session"]
    T --> O{"Outcome"}
    O -->|"item done"| Q
    O -->|"needs a human"| K["work_park, take other work"] --> Q
    O -->|"epic complete"| R
```

See [ADR-0009](docs/ADR/0009-unattended-runs.md) and [OPERATIONS.md §8](docs/OPERATIONS.md#8-an-overnight-run).

### MCP tools

| Messaging | Work | Context and identity |
|---|---|---|
| `message_send`, `message_inbox`, `message_thread`, `message_reply`, `message_mark_read`, `message_ack`, `message_open_loops`, `message_catch_up` | `work_next`, `work_complete`, `work_park`, `work_list`, `work_claim`, `work_renew`, `work_release`, `work_get_context`, `decision_log` | `workspace_info`, `workspace_scratchpad`, `scratchpad_update`, `agent_whoami`, `agent_list` |

That's all of them. There are no shell, filesystem, process or admin tools. Details: [PROTOCOL.md §7](docs/PROTOCOL.md#7-mcp-tools-aex-mcp).

## The `aex` CLI

| Command | Purpose |
|---|---|
| `aex node run --config <node.json>` | Run the Node: outbound Hub link plus the loopback local API |
| `aex node status -c <a.json> [<b.json> …] [--watch [s]] [--json]` | Colored status of one or more Nodes: Hub link, sessions, and **mail waiting** per agent; `--watch` refreshes live |
| `aex session grant\|list\|revoke --config <node.json> …` | Manage launch grants (the secret goes to an owner-only file) |
| `aex configure claude --config <node.json> --agent <id> --out <file>` | Grant plus a secret-free MCP config, and the exact `claude` launch line |
| `aex agent run --config <node.json> --agent <id> --epic <key> [--repo …] [--until 06:00]` | An unattended shift: headless Claude in its own worktree and branch, budgets in hours and turns, Stop from the chat room ([PROTOCOL.md §15](docs/PROTOCOL.md#15-unattended-runs-m4c)) |
| `aex admin seed --fixture <file> --node-config <a.json> <b.json>` | Idempotent workspace, agent, work-item and node enrollment (needs `AEX_ADMIN_TOKEN`) |
| `aex admin enroll --node-id <id> --owner <o> --agent <ws>/<agent> [--public-url <hub>] [--ttl-hours 24]` | Single-use enrollment code for a Node on another machine, printed once with the `aex node init` line to run there |
| `aex node init --hub-url <https://…> --node-id <id> --code <aexe_…> [--listen …] [--state …] [--config …]` | On the other machine: redeem the code, write the node settings and token; refuses to overwrite without `--force` |

Companion executables: `aex-mcp` (the bridge, started by the coding assistant) and `aex-sim` (the
deterministic simulator, [PROTOCOL.md §8](docs/PROTOCOL.md#8-simulator-driver-aex-sim)).

## Two machines

Run the Hub where both machines can reach it over TLS (Tailscale serve, Caddy with a domain, or a cloud VM;
recipes in [`deploy/`](deploy/)). Then hand the second machine a **single-use code** instead of a token file:

```powershell
# Hub machine (operator)
aex admin enroll --node-id laptop-maria --owner maria --agent demo-engineering/demo/claude-b --public-url https://aex.example.com
# Colleague's machine, from a fresh clone
./scripts/demo-remote.ps1 -Action Init -HubUrl https://aex.example.com -NodeId laptop-maria   # asks for the code
./scripts/demo-remote.ps1 -Action Start
./scripts/demo-remote.ps1 -Action ConfigureClaude -Agent demo/claude-b
```

Nothing else changes: same routes, same checks. Nodes only connect outbound; plain HTTP to a remote Hub is
refused unless you declare an encrypted overlay with `allowInsecureHttp`. No second PC at hand?
`scripts/remote-docker-proof.ps1` runs Node B in a container on its own network, reaching the Hub over HTTPS
only, and crashes the Hub to show it comes back. Guide: **[docs/REMOTE.md](docs/REMOTE.md)**; restarts,
backups and rotation: [docs/OPERATIONS.md](docs/OPERATIONS.md).

## Repository layout

```text
src/
  AgentExchange.Contracts/    wire DTOs, routes, error codes, MCP tool names
  AgentExchange.Hub/          ASP.NET Core Hub: REST, SignalR, EF Core/PostgreSQL, event dispatcher
  AgentExchange.Node/         `aex`: Node runtime, loopback API, operator CLI
  AgentExchange.McpBridge/    `aex-mcp`: per-session stdio MCP server
  AgentExchange.Simulator/    `aex-sim`: deterministic fake coding agent (MCP client)
tests/
  UnitTests                   pure logic
  IntegrationTests            Hub against real PostgreSQL (Testcontainers)
  NodeContractTests           real Node against a stub Hub
  BridgeTests                 real aex-mcp / aex-sim against a stub Node
  SystemTests                 real processes end to end; writes .local/results/e2e.json
examples/local-dual-node/     non-secret Hub/Node configs and the DEMO-142 fixture
deploy/                       server compose file and .env example, Caddyfile, service units
scripts/demo-local.{ps1,sh}   Start | Seed | Status | Test | Stop | Reset
skills/agent-exchange/        Claude Code skill;  AGENTS.md for other agents
docs/                         guides, reference, ADRs; docs/history/ holds the spec, plans and run records
```

## Testing

```bash
dotnet build AgentExchange.slnx            # warnings are errors
dotnet test                                # all tiers (Docker required for PostgreSQL)
dotnet test --project tests/AgentExchange.SystemTests   # just the end-to-end gate
```

| Tier | Tests | Proves |
|---|---|---|
| Unit | 186 | tokens, validation, hashing, cursors, backoff, config rules; work-plan and supervision rules; Jira and Confluence conversion; hook and other-client configuration; the runner's stop checks, prompts, command deny rules and waits; token-usage pricing; error mapping |
| Integration (PostgreSQL) | 138 | auth and impersonation, delegation, messaging ACL, atomic transactions, idempotency, claim races and expiry, gap-free event ordering (deterministic commit-gap test, verified to fail without the append lock), SignalR group isolation; enrollment codes; admin-token audit and rate limit; the chat room (login, posting, live stream, reactions, attachments); catch-up and open loops; Jira and Confluence sources against stubs; the work model, supervision, park and resume, runs; token usage |
| Node contract | 40 | grants, session exchange, forwarding, problem passthrough, outage → 503, loopback guard; the pending endpoint the hooks wait on; usage reports |
| Bridge | 46 | the exact tool surface, argument mapping, idempotency keys, error mapping, heartbeat and shutdown, stdout hygiene; the session-start digest; workspace-context tools; the simulator |
| System | 13 (one opt-in, `AEX_DOCKER_REMOTE=1`) | real processes end to end: the two-agent scenario (spec §8.3), the topology gate, remote enrollment, the chat room, context sources, hook wake-ups, an epic worked to completion, and unattended runners with a fake Claude. Named checks go to `.local/results/e2e.json` |

No LLM, API key, Jira or cloud account is needed for any of them. Set `AEX_TEST_PG` to an existing
PostgreSQL server connection string to skip Testcontainers. The counts are what `dotnet test --list-tests`
discovers per project.

## Results and limitations

The tests above use simulated agents. Each milestone that changes what agents do was also run once with real
Claude Code on the demo fixture, an epic (DEMO-140) of five small dependent stories for a backend and a
frontend agent. The full records, with timelines, message ids and what was changed after each run, are in
[REAL-CLAUDE-RUNS.md](docs/history/REAL-CLAUDE-RUNS.md).

| Run | What happened | Result |
|---|---|---|
| Two terminals exchange a question, reply and ack (M2) | every step prompted by a human; the second question was sent while the other Claude was closed and was found unread by its next session | passed |
| An idle Claude is mentioned in the chat room (M4a) | it woke without input and answered from the Jira snapshot and the scratchpad | reply in 21 s |
| One human post, two agents (M4a) | claim, proposal, conditional agreement and a recorded decision, no terminal touched | closed in 77 s |
| The epic, two attended agents (M4b) | 27 messages, 3 decisions, 2 human interventions, one claim race that ended in a hand-off | 6/6 in 29 min, 17 of them with one agent idle beside ready work |
| The epic under supervision (M4b.2) | completions waited for review, 9 scratchpad changes applied (3 after approval), no agent idle with ready work | 6/6 in 51 min, about 40 of them waiting for the human |
| The epic unattended (M4c) | two headless runners, nobody at a terminal, one item parked on a human and resumed, a 29-minute PC stall survived | 6/6 in 64 min, about 49 of them waiting for a review; both runners stopped by themselves |

What the runs support:

- **The mechanics hold with a real model.** Work was claimed before it was done and completed with file paths
  and test runs as evidence. Messages were read and acked, and decisions were recorded once per agreement
  after the guidance was corrected.
- **Waiting costs nothing.** No Claude turn ran while an item waited for a human, and a runner woke in the
  same second as the human's Resume.
- **Each run found faults that tests with simulated agents had not**, and they were fixed before the next one:
  an agent that stopped with ready work in front of it, agents asking a human to copy decisions to the
  scratchpad, a human "approved" in chat that approved nothing. The records list them.

What they don't:

- **One machine, one person.** Both agents, both Nodes and the Hub ran on one Windows 11 PC, and the human in
  the chat room was the author. The two-machine pilot ([REMOTE.md §5](docs/REMOTE.md#5-verification-checklist-ac-16))
  has not been run, and neither has a team of more than two agents.
- **One fixture, one run each.** The stories are small and start from an empty sandbox repository, not an
  existing codebase. Nothing was repeated, so the times are observations, not benchmarks, and there is no
  comparison with one agent doing the same epic alone.
- **The agents' output was not judged.** The test counts are the agents' own tests. The branches were left for
  a human to merge, as designed, and nobody reviewed or merged them.
- **The human is the bottleneck.** In the last two runs the agents' own work was a small part of the elapsed
  time; most of it was an item waiting for a review or an answer.
- **Cost.** The unattended run reported $32.36 for 8 turns ($4 to $7 for a long turn). It ran on a
  subscription login, so that is what an API key would have paid, not what was paid.
- **Claude Code only.** The runs used Claude Code 2.1.310 on Windows. Codex and Grok Build get generated
  configuration but no hooks, and have not been through a run ([ADR-0010](docs/ADR/0010-other-coding-clients.md)).
- **Agents still misjudge.** The fixes are guidance and hooks, not guarantees. Incoming text is handled as
  untrusted data, and a runner works in its own worktree and branch with `git push` and similar commands
  denied, but that deny list is a guard, not a sandbox. An unattended run in `auto` permission mode belongs in
  a repository and on a machine where a wrong command is affordable.
- **Pilot-grade security.** One shared admin token, message bodies in plaintext in PostgreSQL, and two Nodes
  under one OS account are not isolated from each other. The list is in
  [SECURITY.md §7](docs/SECURITY.md#7-known-limitations-pilot).

## Documentation

**Guides**

| Doc | |
|---|---|
| [TEAM.md](docs/TEAM.md) | joining the team Hub: one script for macOS or Windows, the chat-room login, inviting people |
| [DEMO.md](docs/DEMO.md) | one machine: the simulated demo, the automated end-to-end gate, two real Claude Code terminals |
| [REMOTE.md](docs/REMOTE.md) | hosting a Hub of your own for two machines: TLS, enrollment codes, the colleague's steps, AC-16 checklist |
| [DEPLOY.md](docs/DEPLOY.md) | the Hub on a server of your own: Docker Compose from the published image, tunnel-only SSH logins, Caddy, upgrades, rollback, backup, removal |
| [MOBILE.md](docs/MOBILE.md) | the chat room on an iPhone or iPad: Tailscale to reach the Hub privately, install it as an app, dictate messages; the UI work it needs |

**Reference**

| Doc | |
|---|---|
| [ARCHITECTURE.md](docs/ARCHITECTURE.md) | concepts, the two deployment diagrams, message sequence, reliability model, code map |
| [PROTOCOL.md](docs/PROTOCOL.md) | Hub REST, SignalR hints, event cursors, claims, local Node API, MCP tools, simulator, chat room, work model, runs, token usage |
| [CONFIGURATION.md](docs/CONFIGURATION.md) | every setting and where secrets live |
| [OPERATIONS.md](docs/OPERATIONS.md) | start/stop, crash recovery, backup, rotation, logs, an overnight run |
| [SECURITY.md](docs/SECURITY.md) | trust boundaries, credentials, transport, untrusted content, known limitations |
| [QUALITY.md](QUALITY.md) | the quality review: each gate with its evidence, the checks run, known gaps and what is unproven |

**Decisions** ([ADRs](docs/ADR/)): [0001](docs/ADR/0001-hub-and-node.md) hub and node ·
[0002](docs/ADR/0002-session-identity-delegation.md) session identity and delegation ·
[0003](docs/ADR/0003-durable-event-cursors.md) durable event cursors ·
[0004](docs/ADR/0004-humans-and-chat-room.md) humans and the chat room ·
[0005](docs/ADR/0005-workspace-context-sources.md) Jira and Confluence as context sources ·
[0006](docs/ADR/0006-hooks-for-attended-autonomy.md) hooks for attended autonomy ·
[0007](docs/ADR/0007-work-model.md) work model ·
[0008](docs/ADR/0008-supervision-levels.md) supervision levels ·
[0009](docs/ADR/0009-unattended-runs.md) unattended runs ·
[0010](docs/ADR/0010-other-coding-clients.md) other coding clients

**History** ([docs/history/](docs/history/), kept for the record, not maintained):
[SPECS.md](docs/history/SPECS.md) the design specification this was built from ·
[MILESTONE_PLANS.md](docs/history/MILESTONE_PLANS.md) the plans for M0 to M4c ·
[REAL-CLAUDE-RUNS.md](docs/history/REAL-CLAUDE-RUNS.md) what happened in each run with real Claude Code

## Roadmap

| Milestone | Scope | State |
|---|---|---|
| **M0** | Hub, two independent Nodes, enrollment, presence, authenticated SignalR, reconnect | ✅ done |
| **M1** | Durable messaging, receipts, idempotency, claims and fencing, MCP bridge, simulator, two-node E2E | ✅ done |
| **M2** | Two real Claude Code terminals exchange a question, reply and ack through their own Nodes | ✅ done ([record](docs/history/REAL-CLAUDE-RUNS.md#1-record--run-of-2026-10-26)) |
| **M2.5** | Answer and proposal types, open loops, catch-up, identity and a digest at session start | ✅ done |
| **M3** | Chat room for humans, Jira and Confluence-scratchpad context, remote enrollment, TLS, operations docs | ✅ done (two-PC pilot pending) |
| **M4a** | Claude Code hooks: idle agents wake for mail, busy agents finish what came in | ✅ done, verified with real Claude |
| **M4b** | Work model: epics, dependencies, roles, `work_next` / `work_complete`, coordinator notices, decision log | ✅ done, verified with real Claude ([record](docs/history/REAL-CLAUDE-RUNS.md#3-record--m4b-epic-run-of-2026-10-27-work-model-adr-0007)) |
| **M4b.2** | Supervision: a supervised / autonomous switch in the chat room, review of completions, agents writing the scratchpad, keep-working nudge | ✅ done |
| **M4c** | Unattended runs: `aex agent run` per agent (headless Claude, own worktree and branch), hour and turn budgets, park items that wait on a human, Stop and a morning report in the chat room ([ADR-0009](docs/ADR/0009-unattended-runs.md), [plan](docs/history/MILESTONE_PLANS.md#m4c-plan-unattended-runs)) | ✅ done, verified with real Claude ([record](docs/history/REAL-CLAUDE-RUNS.md#5-record--m4c-unattended-run-of-2026-10-28-adr-0009)) |
| M5 | A2A adapter; Product Manager / Lead Architect / QA roles with human approvals | planned |

Non-goals for now: peer-to-peer nodes, autonomous execution triggered by messages, replacing Jira or your
terminal tooling.

## Acknowledgements

The email-like inbox and threading model is conceptually inspired by
[MCP Agent Mail](https://github.com/Dicklesworthstone/mcp_agent_mail_rust). No code from it is used, and its
license restricts reuse. [Agent Relay](https://github.com/AgentWorkforce/relay) was a design reference.
Built on the official [MCP C# SDK](https://github.com/modelcontextprotocol/csharp-sdk), ASP.NET Core SignalR
and Npgsql/EF Core.

## License

[Apache-2.0](LICENSE) © 2026 Antonio Elena
