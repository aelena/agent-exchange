# Two machines: running AgentExchange with a colleague

> **Joining the team Hub?** Use [TEAM.md](TEAM.md): one script on macOS or Windows, plus the chat-room login.
> This page is the background for hosting a Hub of your own and for the AC-16 pilot checklist.

This is the end-to-end guide for the M3 pilot: your machine and a colleague's machine, each with its own Node
and Claude Code, talking through one Hub. The architecture is the same as the one-machine demo
([ARCHITECTURE.md §2](ARCHITECTURE.md#2-deployment-one-machine-and-two-machines-use-the-same-architecture));
only the Hub URL, TLS and the way credentials reach the second machine differ.

```text
  your machine (operator)                       colleague's machine
  Hub :7000 ── PostgreSQL                       (nothing listens on the network)
     ▲  ▲                                       Node B  ──outbound HTTPS/WSS──▶ https://aex.example.com
     │  └── Node A ◀── aex-mcp ◀── Claude A       ▲
     └─── TLS (Tailscale serve / Caddy / cloud)   └── aex-mcp ◀── Claude B
```

Steps: [1 decide where the Hub runs](#1-before-you-start) → [2 make it reachable over TLS](#2-hosting-the-hub)
→ [3 enroll the colleague's machine with a code](#3-enrollment) → [4 their steps](#4-the-colleagues-steps)
→ [5 verify (AC-16)](#5-verification-checklist-ac-16). [6](#6-proof-without-a-second-pc) shows the same
checks without a second PC; [7](#7-troubleshooting) is troubleshooting.

## 1. Before you start

- Both machines: .NET SDK 10, git, a clone of this repository. The Hub machine also needs Docker (for
  PostgreSQL, or the whole Hub in Compose).
- Pick ids: one **node id per machine** (e.g. `laptop-antonio`, `laptop-maria`) and one **runtime agent per
  Claude** (e.g. `demo/claude-a`, `demo/claude-b`) in a shared workspace (`demo-engineering`).
- Nodes only connect **out** to the Hub. Only the Hub (or its proxy) needs to be reachable, on one port.

## 2. Hosting the Hub

| Option | Reachable by | TLS | Effort | Good for |
|---|---|---|---|---|
| **A. Tailscale serve** | members of your tailnet only | automatic (`*.ts.net` certificate) | lowest | a pilot between people who can join one tailnet |
| **B. Caddy + DNS** on a machine with a public IP | the internet (firewall it) | automatic (Let's Encrypt) | medium | colleagues outside your network; you own a domain |
| **C. Cloud VM** (any provider) running Compose + Caddy | the internet | automatic | medium, costs money | a Hub that does not depend on your laptop being on |
| D. Hub serves HTTPS itself (Kestrel certificate) | wherever port 7443 is open | your certificate | for experts | internal CA environments; the scripted proof (§6) |

Whatever you choose, run the Hub itself with:

```powershell
./scripts/demo-local.ps1 -Action Start          # on the Hub machine: PostgreSQL, Hub on 127.0.0.1:7000, local Nodes
```

or `docker compose --profile hub up -d --build` (Hub in a container, restarts on its own,
[OPERATIONS.md](OPERATIONS.md)). Keep port 7000 bound to loopback; the TLS front end below is the only thing
exposed.

### A. Tailscale serve

Both people install Tailscale and join the same tailnet (or you share the Hub machine with your colleague's
account). On the Hub machine:

```bash
tailscale serve --bg --https=443 http://127.0.0.1:7000
tailscale serve status          # shows https://<machine>.<tailnet>.ts.net
```

The Hub URL is `https://<machine>.<tailnet>.ts.net`. The certificate is publicly trusted, so Nodes need no
`allowInsecureHttp`. (Plain `http://100.x.y.z:7000` over the tailnet also works, encrypted by WireGuard, but
needs `--allow-insecure-http` on the Node and a non-loopback Hub listener; prefer `serve`.)

### B / C. Caddy with a domain

1. Point a DNS name (`aex.example.com`) at the machine; open TCP 80 and 443 to it, nothing else.
2. Install Caddy and use [`deploy/Caddyfile`](../deploy/Caddyfile) (reverse proxy to `127.0.0.1:7000`,
   WebSockets for SignalR, access log without `access_token`).
3. Start the Hub with `Hub__ForwardedHeaders__Enabled=true` so rate limits and the audit see real client
   addresses ([CONFIGURATION.md](CONFIGURATION.md#12-hub-section)).
4. For a VM, run the Hub as a service: Compose (`restart: unless-stopped`) or
   [`deploy/agentexchange-hub.service`](../deploy/agentexchange-hub.service).

The Hub URL is `https://aex.example.com`.

### Firewall checklist

| Machine | Inbound | Outbound |
|---|---|---|
| Hub host | 443 from the colleagues (or tailnet only); 80 for Caddy's certificate challenge | — |
| Hub host | **never** 7000, 55432, 7101/7102 from the network | |
| Colleague | nothing | 443 to the Hub |

## 3. Enrollment

On the Hub machine, as the operator, with the admin token (demo: `.local/hub/admin.token`):

```powershell
$env:AEX_ADMIN_TOKEN = (Get-Content .local/hub/admin.token -Raw).Trim()
dotnet .local/bin/aex/aex.dll admin enroll --node-id laptop-maria --owner maria `
  --agent demo-engineering/demo/claude-b --device-alias "Maria's laptop" `
  --public-url https://aex.example.com
Remove-Item Env:AEX_ADMIN_TOKEN
```

```text
node       laptop-maria (owner maria)
agents     demo-engineering:demo/claude-b
expires    2026-10-27 11:43 +01:00 (single use; a new code replaces this one)

code       aexe_…

WARNING: this code is shown once and is a secret until it is used: anyone holding it can become this node.
…
On the other machine (from a clone of the repository):
  aex node init --hub-url https://aex.example.com --node-id laptop-maria --code aexe_… --workspace demo-engineering
```

- The agent must exist (the demo seed creates `demo/claude-a` and `demo/claude-b`; `aex admin seed` with
  your own fixture creates others). `--agent` is `<workspace>/<agent id>`; repeat it for more agents, or use
  `--workspace` once and plain agent ids.
- Send the **node id, Hub URL and code** to your colleague over a private channel. The code is single-use,
  expires (24 h by default, `--ttl-hours` up to 168), and is useless for any other node id.
- Issuing again for the same node id invalidates the previous unredeemed code. Nothing is copied between
  machines: the node token is minted when the code is redeemed and exists only on the colleague's disk.

If the Hub machine itself runs Node A for your own Claude, the demo's `demo-node-a` already serves
`demo/claude-a`. Protocol details: [PROTOCOL.md §11](PROTOCOL.md#11-remote-enrollment).

## 4. The colleague's steps

From a fresh clone, on Windows:

```powershell
./scripts/demo-remote.ps1 -Action Init -HubUrl https://aex.example.com -NodeId laptop-maria
#   asks for the code without echo; publishes aex + aex-mcp to .local/bin, redeems the code, writes
#   .local/remote/node.settings.json and .local/remote/state/node.token
./scripts/demo-remote.ps1 -Action Start                       # Node in the background, waits until online
./scripts/demo-remote.ps1 -Action ConfigureClaude -Agent demo/claude-b
#   prints:  claude --mcp-config "…\.local\remote\claude-demo_claude-b.mcp.json" --strict-mcp-config "Start of shift: …"
./scripts/demo-remote.ps1 -Action Status                      # Hub link, sessions, mail waiting
./scripts/demo-remote.ps1 -Action Stop
```

Linux / macOS: `scripts/demo-remote.sh init|start|status|stop|configure-claude` with `--hub-url`, `--node-id`,
`--agent` (same behaviour). Without the scripts: `aex node init …` as printed by the operator, then
`aex node run --config <file>` and `aex configure claude`.

Claude Code setup on their side:

1. Create a working folder for the project (outside this repository, so Claude does not load this repo's own
   context), copy [`skills/agent-exchange`](../skills/agent-exchange/SKILL.md) into its `.claude/skills/`.
2. Start Claude in that folder with the printed `claude --mcp-config … --strict-mcp-config "Start of shift: …"`
   line (drop `--strict-mcp-config` to keep their other MCP servers). The MCP config holds a grant **path**,
   never a secret.
3. The Node must be running whenever Claude is. Messages that arrive while either is off wait in the Hub.

## 5. Verification checklist (AC-16)

AC-16: the two-machine run passes the M1 protocol checks unchanged. Tick each line; record date, Hub option
(A–D), both node ids and anything unusual in the table below.

| # | Check | How | Expected |
|---|---|---|---|
| 1 | Colleague's Node online over TLS | `demo-remote -Action Status` | `● online`, hub `https://…`, `● signalr` |
| 2 | Hub sees both Nodes | operator: `aex node status -c <node-a.json>`; Hub log | `ACT ⚡ node laptop-maria connected` |
| 3 | No token files moved | colleague's `.local/remote/state/node.token` was created by `Init`; nothing copied | only a code was sent |
| 4 | Identity | each Claude: "who am I on AgentExchange?" (`agent_whoami`) | own agent id and own node id |
| 5 | Message | Claude A: ask `demo/claude-b` a question about `DEMO-142` | Claude B finds it in its inbox with sender, subject, body, work item |
| 6 | Reply in thread | Claude B replies | Claude A sees the reply in the same thread |
| 7 | Read and ack are explicit | Hub log | `👁 read` / `✔ ACKED` only after Claude B processed it |
| 8 | Offline delivery | stop Claude B and the colleague's Node; A sends; restart both | message delivered once, unread |
| 9 | Claim | B claims `DEMO-142`; A tries to claim it | A gets `claim_conflict`; release; A can claim |
| 10 | Hub restart | operator restarts the Hub | both Nodes `online` again within about a minute, no duplicates |
| 11 | Plain HTTP refused | `aex node init --hub-url http://<public ip>:7000 …` | rejected unless `--allow-insecure-http` |

Record:

| Date | Hub option | Node ids | Result | Notes |
|---|---|---|---|---|
| | | | | |

## 6. Proof without a second PC

`scripts/remote-docker-proof.ps1` (or `.sh`) runs the same checks with Docker on one machine
([`deploy/remote-proof/compose.yaml`](../deploy/remote-proof/compose.yaml), test `DockerRemoteTests`,
opt-in with `AEX_DOCKER_REMOTE=1`):

- PostgreSQL and the Hub run under Compose (restart policy, health check). The Hub serves HTTPS on 7443 with a
  self-signed certificate generated for the run, using only the stock `Kestrel__Endpoints__Https__*`
  variables.
- **Node A** runs natively and reaches the Hub on the published loopback HTTP port.
- **Node B** runs in its own container on an `internal` Docker network whose only peer is the Hub. It trusts
  exactly the Hub certificate (`SSL_CERT_FILE`), is initialised with `aex node init` and a code issued by
  `aex admin enroll`, and connects to `https://hub:7443`.
- Checks: plain HTTP to the Hub is refused by Node B's config; B is online over HTTPS and SignalR; B cannot
  reach the database, Node A or the host; question → inbox (sender, work item) → reply in thread → read → ack →
  reply acknowledged; B claims `DEMO-142`, A gets `claim_conflict`, B releases. Then **M3-OPS-1**: the Hub's
  dotnet process is killed with `SIGKILL` inside its container, Compose restarts it (`RestartCount` + 1), both
  Nodes come back online on their own, and a second round trip (B asks, A answers) passes.
- Evidence: `.local/results/e2e.json` and `.local/remote-proof/<run>/logs/`. First run: about 8 minutes
  (image builds); later runs reuse the image cache.

What it **proves**: enrollment by code with no token file copied; a Node with no shared filesystem, no access
to the database and no loopback shortcut works over HTTPS + WebSockets with certificate validation; the M1
protocol checks pass unchanged across that boundary; a crashed Hub under Compose is restarted and Nodes
recover unaided.

What it does **not** prove: real internet conditions (latency, NAT, proxies, captive networks), a publicly
trusted certificate or DNS, Tailscale or Caddy specifically, a different OS user or OS on the other side,
Windows-to-Windows file permissions, clock skew between machines, or real Claude Code sessions (it uses the
deterministic simulator). Those are what the manual pilot in §5 is for.

## 7. Troubleshooting

| Symptom | Cause and fix |
|---|---|
| `The Hub rejected the code: … invalid, expired, already used, or not for this node` | Wrong node id, a typo, more than 24 h, already redeemed, or the operator issued a newer one. The message is the same on purpose. Ask for a new code. |
| `TLS to https://… failed … not trusted` | Self-signed or wrong-name certificate. Use Tailscale serve or Caddy (publicly trusted), or install the Hub's certificate on the colleague's machine. Never switch to plain HTTP over the internet. |
| `uses plain HTTP to a non-loopback host` | Use the `https://` URL. Only on an encrypting overlay may you add `-AllowInsecureHttp`. |
| `Cannot reach the Hub at …` | DNS, VPN/tailnet not connected, firewall, or the Hub/proxy down. `curl https://aex.example.com/health/ready` from the colleague's machine should print `Healthy`. |
| `Too many attempts from this address` | The redeem route allows 10 attempts per minute per IP. Wait a minute. |
| `Refusing to overwrite an existing Node` | The machine is already enrolled. To re-enroll (rotation), get a new code and use `-Force` / `--force`. |
| Node `degraded`, reconnect attempts climbing | Hub unreachable. It retries forever with backoff up to 30 s; check `/health/ready` and the proxy. Behind a proxy, WebSockets must be allowed (Caddy does by default). |
| Online, but Claude's AgentExchange tools fail to start (`agent_not_hosted` in the bridge's stderr or the Hub log) | The agent in `ConfigureClaude` is not in the node's allowed list. The operator re-issues a code with the right `--agent`s (or for an existing node: issue, then `Init -Force`). |
| `node_unavailable` in Claude | The Node is not running on that machine: `demo-remote -Action Start`. |
| Port 7101 in use on the colleague's machine | `Init -Listen http://127.0.0.1:7111 -Force` with a new code. |
| Rate limiting or audit shows the proxy's address | Set `Hub__ForwardedHeaders__Enabled=true` (and `KnownProxies` if the proxy is not on loopback). |

More: [OPERATIONS.md](OPERATIONS.md) (restart, backup, rotation), [SECURITY.md](SECURITY.md).
