# Configuration

Every setting of the Hub, the Node, the MCP bridge and the scripts: where it lives, its default, and what
agents can and cannot see. Secrets are always supplied through the environment or owner-only files, never
through checked-in settings files.

- [1. Hub](#1-hub)
- [2. Workspace context sources](#2-workspace-context-sources)
- [3. Node (`aex`)](#3-node-aex)
- [4. MCP bridge (`aex-mcp`) and simulator](#4-mcp-bridge-aex-mcp-and-simulator)
- [5. Where secrets live](#5-where-secrets-live)
- [6. What agents can and cannot see](#6-what-agents-can-and-cannot-see)
- [7. Ports](#7-ports)

## 1. Hub

The Hub is a standard ASP.NET Core application. Settings are read, later sources winning, from:

1. `appsettings.json` (and `appsettings.<Environment>.json`) next to the binary or in the working directory;
2. an optional extra file given with `--settings <file>` (the demo uses
   [`examples/local-dual-node/hub.settings.example.json`](../examples/local-dual-node/hub.settings.example.json));
3. environment variables, where `:` becomes `__` (for example `Hub__NodeRequestsPerMinute=600`);
4. the command line (`--Hub:NodeRequestsPerMinute 600`, `--urls http://0.0.0.0:7000`).

### 1.1 Required

| Setting | Environment variable | Meaning |
|---|---|---|
| `ConnectionStrings:Hub` | `ConnectionStrings__Hub` | PostgreSQL connection string, e.g. `Host=db;Port=5432;Database=agentexchange;Username=aex;Password=…`. The Hub refuses to start without it. **Secret** (password): use the environment, never a checked-in file. The demo's `aex-dev-only` password is for the loopback-only demo database. |
| `Hub:AdminToken` | `AEX_ADMIN_TOKEN` (preferred) or `Hub__AdminToken` | Operator token for `/api/v1/admin/*` (seed, enroll, enrollment codes). Empty = admin routes refuse everything. **Secret.** Generate 32 random bytes; the demo keeps one in `.local/hub/admin.token`. |

### 1.2 `Hub` section

| Key | Default | Meaning |
|---|---|---|
| `ApplyMigrationsOnStartup` | `true` | Apply EF Core migrations and the built-in identities (`system`, `hub-ui`) at start. With `false`, `/health/ready` stays unhealthy until the schema is current. |
| `NodeHeartbeatSeconds` | `30` | How often Nodes are told to heartbeat. |
| `NodePresenceLeaseSeconds` | `90` | Node presence lease granted per connect or heartbeat. |
| `SessionLeaseSeconds` | `120` | Agent-session presence lease; bridges heartbeat well inside it. |
| `SessionMaxIdleHours` | `12` | Hard delegation expiry after the last session heartbeat. |
| `EventPageMaxSize` | `500` | Maximum page of the Node event feed. |
| `NodeRequestsPerMinute` | `1200` | Fixed-window rate limit per authenticated node (`429` beyond it). |
| `RedeemRequestsPerMinutePerIp` | `10` | Fixed-window limit on anonymous enrollment-code redemption per client IP ([PROTOCOL §11](PROTOCOL.md#11-remote-enrollment)). |
| `AdminFailedAttemptsPerMinutePerIp` | `10` | Wrong admin tokens allowed per client IP per minute (fixed window). Once reached, every admin request from that address gets `429 rate_limited` until the window ends, the right token included. Each wrong token is audited as `admin.authenticate`. |
| `ForwardedHeaders:Enabled` | `false` | Trust `X-Forwarded-For` / `X-Forwarded-Proto` from a reverse proxy, so the client IP (rate limits, audit) and scheme are the real ones. Only requests from loopback or the lists below are trusted. Turn it on only when the Hub is reachable **solely** through the proxy. |
| `ForwardedHeaders:KnownProxies` | `[]` | Extra proxy IPs to trust, e.g. `Hub__ForwardedHeaders__KnownProxies__0=10.0.0.5`. |
| `ForwardedHeaders:KnownNetworks` | `[]` | Proxy networks in CIDR, e.g. `172.18.0.0/16` for a proxy container on a Docker network. |
| `UiKeysDirectory` | unset | Directory for the Data Protection key ring that signs the chat-room cookies. Unset, the framework default applies: the user profile on a workstation, and in a container a directory that dies with it, so every restart or deploy asks the humans to log in again. `deploy/compose.yaml` sets `/keys` on a named volume. The directory must be writable by the Hub's user; the image creates it owned by `app`. |

### 1.3 Listening addresses and HTTPS

| Setting | Example | Notes |
|---|---|---|
| `Urls` / `ASPNETCORE_URLS` / `--urls` | `http://127.0.0.1:7000` | Plain HTTP listener(s). Demo: loopback only. Container: `http://0.0.0.0:7000` (published on `127.0.0.1` by Compose). |
| `Kestrel:Endpoints:Https:Url` | `https://0.0.0.0:7443` | HTTPS served by the Hub itself. When any `Kestrel:Endpoints` entry exists, `Urls` is ignored: declare the HTTP endpoint too (`Kestrel:Endpoints:Http:Url`) if you still want it (the Compose health check uses `:7000`). |
| `Kestrel:Endpoints:Https:Certificate:Path` | `/certs/hub.pfx` | PFX/PKCS#12, or a PEM certificate with `…:KeyPath` for the PEM key. |
| `Kestrel:Endpoints:Https:Certificate:Password` | (env) | **Secret**: `Kestrel__Endpoints__Https__Certificate__Password`. |

These are the stock ASP.NET Core keys; nothing AgentExchange-specific is needed. The scripted proof
([REMOTE.md](REMOTE.md#6-proof-without-a-second-pc)) runs the Hub container with exactly these environment variables and a
per-run self-signed certificate. For a certificate other machines trust without extra steps, prefer a reverse
proxy with automatic certificates (Caddy) or Tailscale serve, see [REMOTE.md](REMOTE.md#2-hosting-the-hub).

### 1.4 Logging

`Logging:LogLevel:*` as usual in ASP.NET Core (`appsettings.json` keeps framework noise at `Warning`). The
console logger prints coloured lines; `NO_COLOR=1` or `AEX_COLOR=0` turns colour off. Activity lines tagged
`ACT` (send, reply, read, ack, claim, session start and end) name agents, threads and work items, never
message bodies or tokens. See [OPERATIONS.md](OPERATIONS.md#6-logs-audit-and-health).

## 2. Workspace context sources

Per-workspace Jira and Confluence-scratchpad settings live in the Hub under `Workspaces:{slug}:Jira` and
`Workspaces:{slug}:Scratchpad`, each with a `Mode` of `off`, `fake` or `cloud`. Credentials are referenced by
**environment variable name** and are never stored in the settings file, and Nodes and agents never see them:
the Hub fetches the content and serves bounded, read-only snapshots with their freshness. The keys, the reload
command and the agent tools are specified in [PROTOCOL.md §10](PROTOCOL.md) (M3 track E,
[ADR-0005](ADR/0005-workspace-context-sources.md)).

Atlassian Cloud treats a rejected API token as an **anonymous** request rather than answering `401`: a Jira search
then returns no issues and a private Confluence page answers `404`. The Hub confirms an empty Jira result with
`GET /rest/api/3/myself` and reports `error … check Email and the API token` instead of `ok, 0 issues`; a Confluence
`404` names both causes. `aex admin reload --workspace <ws>` prints each source's status.

Use a **classic** API token ("Create API token" at id.atlassian.com) with `BaseUrl` set to the site, for example
`https://example.atlassian.net`. A token created with scopes is rejected on the site URL. It only works through
`https://api.atlassian.com/ex/jira/<cloudId>` and `…/ex/confluence/<cloudId>`, and then needs the granular scopes
`read:page:confluence` and `write:page:confluence` for the scratchpad. The Hub accepts those base URLs, but Jira
issue links would then point at the API host, so classic tokens are the supported setup for now.

### 2.1 The work plan (M4b)

Agents get "what next" from both sources ([PROTOCOL.md §13](PROTOCOL.md), [ADR-0007](ADR/0007-work-model.md)).
Nothing new is needed in the settings file:

- **Jira:**
  - Put stories under their epic (the `parent` field).
  - Link dependencies with **Blocks** ("A blocks B").
  - Label stories with roles: `role-backend`, `role-frontend`. Change the prefix with
    `Workspaces:{slug}:Jira:RoleLabelPrefix`; an empty prefix turns role labels off.
- **Scratchpad:** add a section like this (columns are matched by name and their order doesn't matter;
  `Key` is required, the rest are optional; extra columns such as `Owner` are ignored):

  ```markdown
  ## Work plan

  | Key | Title | Role | Agent | Depends on | Epic |
  | --- | --- | --- | --- | --- | --- |
  | DEMO-142 | Score contract | backend | demo/claude-b | DEMO-141 | |
  | DEMO-146 | Demo notes | | | DEMO-145 | DEMO-140 |
  ```

  Rows add dependencies, roles and an assigned agent to Jira items. A key that Jira doesn't have becomes a
  scratchpad-only work item. Rows the Hub can't read appear under `scratchpad.problems` in `workspace_info`.
- **Agents' roles** come from the agent definitions (`roles` in the seed file or `aex admin agent`). An item
  with roles goes only to agents that have one of them, and an assigned item goes only to its agent.

After editing either source, run `aex admin reload --workspace <ws>`, or wait for the next periodic refresh.

### 2.2 Supervision and scratchpad writes (M4b.2)

See [PROTOCOL.md §14](PROTOCOL.md) and [ADR-0008](ADR/0008-supervision-levels.md).

| Setting | Default | Meaning |
|---|---|---|
| `Workspaces:{slug}:Supervision` | `supervised` | The level until a human switches it in the chat room (the switch is stored in the database and wins from then on) |
| `Workspaces:{slug}:Scratchpad:AgentWrites` | `true` | Whether agents may change the page with `scratchpad_update` |
| `Workspaces:{slug}:Jira:AgentComments` | `true` | Whether agents may comment on Jira issues with `jira_comment`. They never transition issues. The token's account needs the "Add comments" permission |
| `Workspaces:{slug}:Jira:CommentsPath` | none | `fake` mode only: agents' comments are appended here as JSON lines |
| `Workspaces:{slug}:Scratchpad:WorkingCopyPath` | none | `fake` mode only: where agents' changes go, seeded from `FixturePath` on the first write. Without it the fake is read-only. The demo uses `.local/hub/scratchpad.md` |

- **Per story:** label a Jira issue `aex-supervised` (or `aex-autonomous`), or add a `Supervision` column to the
  scratchpad work plan. The stricter of the story's and the workspace's level applies, so `aex-supervised` keeps a
  story supervised through an autonomous night. The demo's Jira fixture labels DEMO-144 (the server-side score
  cutoff) `aex-supervised`, so after the switch to autonomous it still waits for a human review.
- **Confluence writes** use the same email and token as reads (`ApiTokenEnv`). The token's account needs
  permission to edit the page; with read-only access, writes fail with `scratchpad_read_only` and nothing else
  changes. Jira is never written.

### 2.3 Token usage prices

The usage tracker (PROTOCOL §16) estimates cost from built-in Anthropic list prices (2026-10): Fable 5.1 $10/$50 per
million input/output tokens, Opus 5.5 $4/$20, Sonnet 5.5 $2/$10, Haiku 5.5 $0.10/$0.50, and the older Claude 4.x and 5
families. Models are matched by id prefix, the longest prefix winning. Cache reads default to 0.1x the input price and
cache writes to 1.25x, except where a model has its own cache-read price.

Add or override prices under `Usage:Prices`, for example for the Codex or Grok models a teammate uses (the values
below are examples: check the vendor's current price list):

```json
"Usage": {
  "Prices": [
    { "Prefix": "gpt-5", "Input": 1.25, "Output": 10, "CacheRead": 0.125 },
    { "Prefix": "grok-code-fast", "Input": 0.2, "Output": 1.5 }
  ]
}
```

On a server deployed with `deploy/compose.yaml` the same works as environment entries in the compose file
(`Usage__Prices__0__Prefix`, `Usage__Prices__0__Input`, …). Models without a price still count tokens.

## 3. Node (`aex`)

One JSON settings file per Node (examples:
[`node-a.settings.example.json`](../examples/local-dual-node/node-a.settings.example.json)). It holds **no
secret**; `aex node init` writes one for a remote machine. Relative paths resolve against the working
directory of `aex`.

| Key | Required | Meaning |
|---|---|---|
| `nodeId` | yes | Node identity; letters, digits, `.`, `-`, `_` (≤ 100). Must match the node the token was issued for. |
| `hubUrl` | yes | Hub base URL. `https://…` for anything not on this machine. |
| `listenUrl` | yes | Loopback URL of the local API used by bridges and the CLI, e.g. `http://127.0.0.1:7101`. Only loopback IPs are accepted. |
| `stateDir` | yes | Private state directory: `node.token`, `admin.token`, `cursor.json`, `grants/`, `node.pid`. Owner-only on Unix; on Windows keep it in your profile and out of synced folders. |
| `deviceAlias` | no | Friendly machine name shown in status. |
| `defaultWorkspace` | no | Workspace used when a CLI command omits `--workspace`. |
| `allowInsecureHttp` | no (`false`) | Permit `http://` to a **non-loopback** Hub. Only for an overlay that encrypts the link itself (Tailscale, WireGuard). Without it, such a config is rejected at load. Loopback `http://` is always allowed. |

Command-line environment: `AEX_ADMIN_TOKEN` for `aex admin …`; `AEX_ENROLLMENT_CODE` as an alternative to
`aex node init --code` (keeps the code out of shell history); `AEX_CLAUDE` for the Claude Code executable that
`aex agent run` starts (default: `claude` on PATH; on Windows the npm shim resolves to the `claude.exe` next to it);
`NO_COLOR` / `AEX_COLOR=0`.

`aex agent run` (M4c) is configured on its command line, not in this file:
[PROTOCOL.md §15.3](PROTOCOL.md#153-the-runner-aex-agent-run) lists its options. It keeps each run under
`<stateDir>/runs/<runId>/`: the worktree `repo/`, `run.mcp.json`, `run.settings.json`, `run.log` and one
`turn-NNN.jsonl` per turn. Nothing there is secret: the grant stays in `grants/`, and the run revokes it when it stops.

The Node's reconnect behaviour is fixed (not configurable): exponential backoff with full jitter from 0.5 s up
to 30 s, unlimited retries, REST catch-up from the durable cursor after every connect.

## 4. MCP bridge (`aex-mcp`) and simulator

The bridge is started by the coding assistant from the MCP config that `aex configure claude` writes:
`--node-url http://127.0.0.1:<port>` (or `AEX_NODE_URL`) and `--grant-file <path>` (or `AEX_GRANT_FILE`),
optionally `--runtime-ref <text>`. Only loopback node URLs are accepted. The MCP config contains the grant
file **path**, never the grant itself. `aex-sim` takes the same two options plus `--bridge <aex-mcp path>`
([PROTOCOL §8](PROTOCOL.md#8-simulator-driver-aex-sim)).

`aex configure claude` finds the bridge in this order: `--bridge`, beside `aex`, the published layout
`.local/bin/aex-mcp/` (what the demo and remote scripts publish), then the repository's Debug build.

## 5. Where secrets live

| Secret | Lives in | Never in |
|---|---|---|
| PostgreSQL password | Hub environment (`ConnectionStrings__Hub`); Compose file for the loopback demo database only | checked-in settings for a shared Hub |
| Admin token | Hub environment `AEX_ADMIN_TOKEN`; operator's shell when running `aex admin …`; demo: `.local/hub/admin.token` | Node machines, agents, MCP configs |
| HTTPS certificate password | Hub environment | settings files |
| Enrollment code `aexe_…` | shown once by `aex admin enroll`; sent privately to the other machine's owner; spent on first use | chats, tickets, logs (the Hub stores only its hash) |
| Node token `aexn_…` | `<stateDir>/node.token` on that one machine (owner-only) | any other machine; it is minted when the code is redeemed and never travels |
| Launch grant `aexg_…` | `<stateDir>/grants/*.grant`, referenced by path from MCP configs | MCP configs, prompts |
| Delegation and local session tokens | process memory of the Node and bridge | disk |
| Jira / Confluence tokens | Hub environment variables named in the workspace settings | Nodes, agents, settings files |

Full model: [SECURITY.md](SECURITY.md).

## 6. What agents can and cannot see

An agent sees only what its MCP tools return, through its own Node, for its own runtime agent and workspace:

| Agents can see | Agents cannot see |
|---|---|
| Their identity (agent id, workspace, node id, session id) and Node/Hub connectivity | Any token: node token, admin token, grants, delegations, enrollment codes |
| Runtime agents of their own workspace and whether they have a live session | Other workspaces, their agents or messages |
| Their inbox and threads they take part in (bodies are untrusted data) | Threads they are not part of; other agents' inboxes |
| Work items of their workspace with their plan (state, dependencies, roles, assignment), claims, recent linked threads, and the workspace's decision log | Hub settings, connection strings, Jira/Confluence URLs credentials or hosts beyond what the context tools return |
| Workspace context served by the Hub (track E): Jira fields and the scratchpad snapshot with freshness | The Hub database, audit log, other machines' files or processes |

There are no shell, filesystem, process or admin tools ([PROTOCOL §7](PROTOCOL.md#7-mcp-tools-aex-mcp)).

## 7. Ports

| Port | Who | Bound to | Notes |
|---|---|---|---|
| 7000 | Hub HTTP | demo: `127.0.0.1`; container: `0.0.0.0` inside, published on `127.0.0.1` | health checks use it |
| 7443 | Hub HTTPS (optional) | as configured | open to the other machines, or keep it private behind a proxy |
| 443 | reverse proxy (Caddy) or Tailscale serve | public or tailnet | the only port remote Nodes need |
| 7101, 7102 | Node local APIs | loopback only | never exposed; one per Node on a machine |
| 55432 | demo PostgreSQL | `127.0.0.1` | the containerised Hub reaches it as `db:5432` |

Nodes open **no inbound port** towards the network; they only connect out to the Hub.
