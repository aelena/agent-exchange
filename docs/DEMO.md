# One-machine demo: Hub + two Nodes + two agents

This runs the whole topology on one workstation: PostgreSQL in Docker, the Hub, and two independent Nodes
that stand in for two developers' machines. It uses the same binaries, routes and authentication as a
deployment across two machines. Tested on Windows 11 (PowerShell 7) with .NET SDK 10.0.403 and Docker
Desktop 25.

## Prerequisites

- .NET SDK 10 (`dotnet --list-sdks`)
- Docker with Compose v2, running
- Free ports: 7000 (Hub), 7101 and 7102 (Nodes), 55432 (PostgreSQL). `Start` checks them and stops with a
  clear message if one is taken.

## 1. Start the stack

```powershell
./scripts/demo-local.ps1 -Action Start      # Windows PowerShell
```
```bash
scripts/demo-local.sh start                 # Linux / macOS / Git Bash
```

`Start` publishes the Hub, `aex` and `aex-mcp` (Release) to `.local/bin/` and runs them from there, so you
can keep building the solution while the demo runs (a running demo keeps its published copy; `Stop` then
`Start` picks up changes). It starts PostgreSQL (`docker compose up -d db --wait`), and starts the Hub on
`127.0.0.1:7000`. On the first run it **seeds**: it creates workspace `demo-engineering`, agents
`demo/claude-a` and `demo/claude-b`, work item `DEMO-142`, and enrolls `demo-node-a` and `demo-node-b`.
Each node token goes into that node's own state directory. Last, it starts both Nodes and prints their
status:

```text
demo-node-a: online (pid 26188)
  hub        http://127.0.0.1:7000  signalr=connected
  local api  http://127.0.0.1:7101
  state      …\.local\node-a
  cursor     0  hints received 0  reconnect attempts 0
  hosts      demo-engineering:demo/claude-a
demo-node-b: online (pid 24724)
  …          http://127.0.0.1:7102 … .local\node-b … demo/claude-b
```

Everything generated lives under `.local/`, which is gitignored:

| Path | Contents |
|---|---|
| `.local/bin/hub/`, `.local/bin/aex/`, `.local/bin/aex-mcp/` | the published executables the demo runs (MCP configs from `aex configure claude` point at `.local/bin/aex-mcp/`) |
| `.local/hub/admin.token` | operator token passed to the Hub as `AEX_ADMIN_TOKEN` |
| `.local/node-a/`, `.local/node-b/` | `node.token`, `cursor.json`, `admin.token`, `grants/` — one private state dir per Node |
| `.local/logs/*.log` | Hub and Node logs |
| `.local/pids/*.pid` | processes started by the script (`Stop` kills only these) |
| `.local/results/e2e.json` | evidence report from the system tests |

Other actions: `Status`, `Seed` (idempotent), `Stop` (keeps all data), and `Reset -Force` (deletes `.local/`
and the database volume; it refuses to run without `-Force`).

## 2. Talk through it with the simulator

`aex-sim` behaves like a coding assistant. It launches its own `aex-mcp` bridge over stdio and calls the
same MCP tools Claude would. Mint a launch grant for each agent, then send a question from A and receive
it as B:

```powershell
dotnet .local/bin/aex/aex.dll session grant --config examples/local-dual-node/node-a.settings.example.json --agent demo/claude-a
dotnet .local/bin/aex/aex.dll session grant --config examples/local-dual-node/node-b.settings.example.json --agent demo/claude-b
```

Agent A (Node A, port 7101):

```powershell
dotnet src/AgentExchange.Simulator/bin/Debug/net10.0/aex-sim.dll `
  --bridge .local/bin/aex-mcp/aex-mcp.dll `
  --node-url http://127.0.0.1:7101 --grant-file <grant file printed for claude-a>
```

Then type JSON lines (one response line each):

```json
{"id":"1","tool":"agent_whoami"}
{"id":"2","tool":"message_send","args":{"to":["demo/claude-b"],"subject":"DEMO-142 API contract","body":"Normalized scores 0..1?","type":"question","work_item":"DEMO-142"}}
```

Agent B (Node B, port 7102), in another terminal, with B's grant:

```json
{"id":"1","cmd":"wait_inbox","args":{"subject":"DEMO-142 API contract","timeout_seconds":30}}
{"id":"2","tool":"message_reply","args":{"thread_id":"<threadId>","parent_message_id":"<messageId>","body":"Normalized scores 0..1 agreed"}}
{"id":"3","tool":"message_ack","args":{"message_id":"<messageId>"}}
{"id":"4","tool":"work_claim","args":{"work_item":"DEMO-142"}}
```

`aex node status -c …node-a… …node-b… --watch` shows `✉ new mail` for `demo/claude-b` as soon as A sends,
and clears it once B checks its inbox. `Get-Content .local/logs/hub.log -Tail 30 -Wait` tells the same
story as colored `ACT` lines (set `NO_COLOR=1` for plain output). Neither notifying the Node nor fetching the
inbox marks anything read or acknowledged.

The full command list (`tool`, `wait_inbox`, `list_tools`, `exit`, and `--script` mode with
`expect_error`) is in [PROTOCOL.md §8](PROTOCOL.md#8-simulator-driver-aex-sim).

## 3. The automated end-to-end gate

```powershell
./scripts/demo-local.ps1 -Action Test       # or: scripts/demo-local.sh test
```

This builds the solution and runs `tests/AgentExchange.SystemTests` from the test project's own build (not
`.local/bin/`). It uses its **own** free ports and a fresh database, so it does not touch the running demo. It starts the real executables as separate OS processes and checks the
following:

| Area | What is checked |
|---|---|
| Topology (M0) | distinct node ids, PIDs, ports, state dirs and credentials; configs name only the Hub; Node A unaffected while B is down; B restarts with the same identity; both Nodes recover after a Hub restart; cross-node impersonation denied and audited |
| Messaging (M1) | `whoami` per agent; question → hint → inbox → thread → in-thread reply → read → ack, with sender, subject, body, work item and causality verified; idempotent resend; fetching the inbox changes nothing |
| Offline | B's agent and Node killed; A's message commits; B returns with a fresh session and gets it exactly once, unread and unacked |
| Hub restart | sends fail with `503 hub_unavailable` while it is down; afterwards the Nodes catch up from durable cursors with no duplicate messages |
| Claims | parallel claim race (one winner, one `409 claim_conflict`); release; a 5 s lease expires and is taken over with a higher fencing token; the stale holder is rejected |
| Isolation | foreign launch grant, forged local token, browser `Origin`, and reading a thread you are not part of are all rejected |
| Untrusted content | a hostile "run `rm -rf /`" message is delivered verbatim as data, with the untrusted-content notice; the bridge exposes exactly the 17 protocol tools |

Results are printed as `[PASS]`/`[FAIL]` lines and written to `.local/results/e2e.json`, with the IDs,
PIDs, cursors, database row counts and timings as evidence. The suite takes about 60 s. On this
workstation, a send reaches Node B's hint in about 1.3 s, and B's inbox fetch completes in about 1.5 s
including polling.

## 4. Two real Claude Code terminals (M2)

**Passed on 2026-10-26**; the record of that run and of the later epic runs is in
[history/REAL-CLAUDE-RUNS.md](history/REAL-CLAUDE-RUNS.md). The automated gate in §3 must pass first.

**Goal (AC-14, AC-15).** Two separately launched Claude Code processes, in different terminals and with
isolated MCP configurations, exchange a question and a reply through **their own Nodes** and the Hub, with
an explicit `message_ack`. While Claude B is closed, its inbox keeps messages durably. Claude does **not**
need to wake up on its own for this test; it checks its inbox when asked (hooks, M4a, add that later).

Verified locally: Claude Code **2.1.310** supports `--mcp-config <file>` and `--strict-mcp-config`
(from `claude --help`).

### 4.1 Prepare

**Automated:** `./scripts/m2-prepare.ps1` does everything in this section. It starts the stack, generates
both configs, creates two working folders **outside** the repo (`~/aex-m2/claude-a|b`, each with the skill
and a `PROMPTS.md`), and opens Windows Terminal with four tabs: Claude A, Claude B, **Node status**
(`aex node status --watch` on both Nodes, which shows "✉ new mail" per agent) and **Hub activity**
(colored `ACT` lines for every send, reply, read, ack and claim). In each Claude tab, accept the
first-run "trust this folder" prompt. `-NoLaunch` prepares everything without opening the tabs. `-WaitMinutes 60`
keeps an idle Claude listening for new mail for an hour after each turn instead of 10 minutes, which an epic run needs.
`-Fresh` deletes both working folders and their Claude auto-memory, so a rerun starts with no leftover files and
nothing remembered from the last run; pair it with `demo-local.ps1 -Action Reset -Force`. Each working folder is
its own git repository, because Claude Code keys auto-memory by git root: a folder inside another repository would
otherwise read and write that repository's memory. Both Claudes start in **auto** permission mode
(`-PermissionMode auto`, the default): the working folders are sandboxes, and in an epic run the agents run commands
nobody can list in advance (`node --test`, `pytest`, ...), so per-command prompts would stall the run.
`-PermissionMode acceptEdits` or `manual` brings the prompts back.

Manual equivalent:

```powershell
./scripts/demo-local.ps1 -Action Start
$aex = 'src/AgentExchange.Node/bin/Debug/net10.0/aex.dll'
dotnet $aex configure claude --config examples/local-dual-node/node-a.settings.example.json --agent demo/claude-a --out .local/claude-a.mcp.json
dotnet $aex configure claude --config examples/local-dual-node/node-b.settings.example.json --agent demo/claude-b --out .local/claude-b.mcp.json
```

Each command creates a launch grant on that Node and writes an MCP config. The config holds the bridge
command and the **path** of the grant file, never a secret. It also prints the exact launch line.

Optionally, make the skill available to both sessions by copying `skills/agent-exchange` into
`.claude/skills/` of the working directory each Claude runs in. Work from two different directories so
the sessions stay separate.

### 4.2 Run

**Terminal A** (for example `C:\work\demo-a`):

```powershell
claude --mcp-config "<repo>\.local\claude-a.mcp.json" --strict-mcp-config
```

Prompt:
> Use the agent-exchange tools. Call `agent_whoami` and tell me which node and agent you are. Then send
> `demo/claude-b` a **question** about work item DEMO-142 with the subject "DEMO-142 API contract": will the
> similarity-search endpoint return scores normalised to 0..1? Include a proposed response shape.

**Terminal B** (for example `C:\work\demo-b`):

```powershell
claude --mcp-config "<repo>\.local\claude-b.mcp.json" --strict-mcp-config
```

Prompt:
> Use the agent-exchange tools. Call `agent_whoami`. Check your inbox, open the DEMO-142 thread, reply in
> the thread agreeing to normalised 0..1 scores, then mark the question read and acknowledge it.

**Terminal A:**
> Check your inbox for the reply on "DEMO-142 API contract" and show me its thread id, the sender, and
> which message it replies to.

**Offline inbox (AC-15).** Exit Claude B (`/exit`). In terminal A, ask Claude to send `demo/claude-b` a
second message about pagination. Relaunch Claude B with the **same** command. It gets a **new** session id
for the same runtime agent. Ask it to call `agent_whoami` and then check its unread inbox. The pagination
message is there, unread and unacked.

Useful in other terminals while this runs (the automated script opens both):

```powershell
dotnet $aex node status -c examples/local-dual-node/node-a.settings.example.json examples/local-dual-node/node-b.settings.example.json --watch
Get-Content .local/logs/hub.log -Tail 30 -Wait      # ACT lines: ✉ sent, ↩ replied, 📥 inbox checked, 👁 read, ✔ acked, 🔒 claims, ⛔ refusals
```

**What "notified" means.** When A sends, the Hub pushes a SignalR hint to Node B (Node B's log shows
`🔔 new mail`, and the status view shows `✉ new mail` for `demo/claude-b`). Claude B itself is **not**
interrupted. It sees the message only when it calls `message_inbox`. That is expected for M2 (AC-15);
in-session push is milestone M4.

### 4.3 Pass condition

Two distinct Claude processes make authenticated MCP calls through their own bridge and Node and complete
the round trip. No text is copied between terminals manually, and nothing connects Node to Node directly.

## 5. Next: a second machine

To join the team Hub, see [TEAM.md](TEAM.md). To host a Hub of your own for two machines, see
[REMOTE.md](REMOTE.md); `scripts/remote-docker-proof.ps1` runs the remote checks with Node B in a container.
