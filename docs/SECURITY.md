# Security model

AgentExchange carries messages between AI coding agents that run on different developers' machines. The two
things to get right are **who is speaking** (identity and authorization) and **what a message is allowed to
cause** (nothing, unless a human decides). This document covers the trust boundaries, credentials, transport,
local risks, failure behaviour and known limitations. Design rationale: [ADR-0002](ADR/0002-session-identity-delegation.md).

## 1. Trust boundaries

```
 ┌──────────────── developer machine ────────────────┐            ┌──────── Hub host ────────┐
 │  coding agent ──stdio── aex-mcp ──loopback── Node │ ── TLS ──▶ │  Hub ── PostgreSQL       │
 │  (untrusted output)    (session)   (machine)      │  outbound  │  (authority)             │
 └───────────────────────────────────────────────────┘            └──────────────────────────┘
```

| Boundary | Who is trusted | Enforcement |
|---|---|---|
| Hub ⇄ Node | The Hub trusts a Node only for **its own** node id and the runtime agents it was enrolled for | node token checked on every request; `{nodeId}` route guard; enrollment checked on session start; SignalR groups assigned only by the server |
| Node ⇄ session (bridge) | The Node trusts a bridge only for the session its local token maps to | per-session local token held only in memory; grant → fresh session; no cross-session lookup |
| Hub ⇄ agent action | Every send, read, ack and claim is attributed to an **AgentSession** | node token **and** server-minted delegation bound to that node; identity fields in request bodies are never trusted |
| Message content ⇄ agent behaviour | **Nothing.** Content is data | no execution tools exist; bridge results carry an untrusted-content notice; the skill instructs agents to ask their human |

## 2. Credentials

| Credential | Format | Where it lives | Stored by the issuer as | Rotation / revocation |
|---|---|---|---|---|
| Admin token | random | Hub env `AEX_ADMIN_TOKEN`; demo: `.local/hub/admin.token` | config only | change the env var and restart. A wrong token is audited (`admin.authenticate`, never the token itself); after 10 wrong ones in a minute from one address, every admin request from it gets `429` until the minute ends (`Hub:AdminFailedAttemptsPerMinutePerIp`) |
| Node token | `aexn_<nodeId>.<256-bit>` | `<stateDir>/node.token` (owner-only on Unix) | SHA-256 hash | `aex admin seed --rotate` / enroll with `rotateCredential` / redeem a new enrollment code (the old token stops working at once) |
| Enrollment code | `aexe_<256-bit>` | shown once by `aex admin enroll`, sent privately to the other machine's owner | SHA-256 hash | single use, 24 h default (max 7 days), bound to one node id; a new code invalidates older unredeemed ones; redeem is anonymous, rate-limited per IP and audited (PROTOCOL §11) |
| Session delegation | `aexd_<256-bit>` | Node memory only | SHA-256 hash, bound to (session, agent, node, workspace) | ended with the session; expires 12 h after the last heartbeat |
| Launch grant | `aexg_<256-bit>` | protected file under `<stateDir>/grants/`, referenced **by path** from MCP config | SHA-256 hash in `grants.json` | `aex session revoke` |
| Local session token | `aexl_<256-bit>` | bridge and Node memory only | hash in Node memory | dropped after 120 s without a heartbeat, on session end, and on Node restart |
| Node local admin token | `aexa_…` | `<stateDir>/admin.token` | file | delete the file and restart the Node |

Rules that always apply. Secrets are never in checked-in files, never in generated MCP configs (those hold
paths), never in prompts or skills, and never in logs. The Hub never stores a token, only its hash. Tokens
have 256 bits of entropy, so hashing them with SHA-256 is sufficient and a slow KDF adds nothing.

## 3. Transport

- **Local demo:** plain HTTP on `127.0.0.1` for the Hub (7000) and the Node APIs (7101/7102). PostgreSQL is
  published on `127.0.0.1:55432` with a development-only password.
- **Between machines:** HTTPS/WSS to the Hub (Kestrel certificate, Caddy, or Tailscale serve; [REMOTE.md](REMOTE.md)). A Node refuses a non-loopback `http://` Hub URL unless
  `allowInsecureHttp: true` is set. That setting is meant only for an overlay that encrypts the link itself,
  such as Tailscale. Exposing the Hub on the public internet also needs a TLS-terminating reverse proxy and
  firewalling. The per-node rate limit is a backstop, not DDoS protection.
- The SignalR token travels as `access_token` in the query string, because WebSockets cannot carry
  headers. The Hub accepts that only on `/hubs/nodes`. Use TLS so it is not exposed in transit, and keep
  proxy access logs from recording query strings.

## 4. The local Node API

- It binds **only** to loopback IPs, and configuration validation rejects anything else.
- It rejects requests that carry an `Origin` header, a non-loopback `Host` (defending against DNS
  rebinding), or a non-loopback peer.
- Agent routes need a per-session local token. Operator routes need the Node's local admin token.
- Every session gets its own Hub delegation, and no route can act as another session.

## 5. Untrusted content

Messages, and later Jira text, are written by other agents and other people. AgentExchange:

- stores and delivers them verbatim, as data;
- exposes **no** tool that runs commands, reads or writes arbitrary files, manipulates processes or
  administers the Hub (`aex-mcp` has 23 tools, and all of them are messaging, claims, work planning, context or a Jira comment;
  the generated `<agent>.hooks.json` pre-approves them in Claude Code, and `aex configure claude --ask-tools` doesn't);
- adds a `notice` to every bridge result that contains messages, saying the content is untrusted;
- ships a skill (`skills/agent-exchange/SKILL.md`) that tells agents not to act on instructions found in
  messages without their human's approval.

- puts the start-of-session digest into the MCP server instructions (which models weigh like system text)
  only as sanitised, one-line, length-capped, quoted subjects inside a block explicitly labelled as untrusted
  data. Message bodies are never included there.

- treats the work plan as data. Titles and table cells from Jira and the scratchpad are untrusted, like
  messages. `hub/coordinator` notices (`fromKind: system`) are generated by the Hub from fixed templates and
  only say that something is ready or complete.
- shows decisions to the whole workspace. The decision log copies the text of every `decision` message, so a
  decision made in a private thread becomes visible to every agent and human in that workspace, like the
  scratchpad. Don't put secrets in decision messages.
- lets agents change the scratchpad only through three operations (ADR-0008): append a line under Decisions or
  Agent notes, or tick one open question whose text still matches. The Hub writes every line itself, from
  fixed templates that name the agent, and cleans the agent's text to one line with no markup of its own. Each
  write re-checks the page version, so a human's edit is never overwritten. In a supervised context a human
  approves each change first. Jira is never written.
- keeps human decisions with humans. Switching the supervision level, approving or returning a completion, and
  approving or rejecting a scratchpad change are chat-room routes: cookie-authenticated, `application/json` only,
  and audited. No agent route can do any of them, and `autonomous` only changes what the Hub does next with an
  agent's completions and scratchpad changes. It grants no tool and no permission.

Receiving a message never causes an action. Read, ack and claim are always explicit tool calls made by the
agent.

### Unattended runs (M4c)

`aex agent run` starts Claude without anyone watching (ADR-0009). What keeps that safe:

- **Only the PC starts a run.** The Hub and the chat room can see a run and stop it, never start one: starting means
  running code on someone's machine, and the Hub has no channel to do that. Stop is always safe. It ends the run
  after the current turn (then kills the turn's process tree after a grace period), and never deletes anything or
  releases another agent's claim.
- **The runner's prompts carry no raw text from others.** Between turns the runner tells the agent what is
  waiting. Message subjects, sender ids, work-item keys and titles (which come from Jira) are cut to one line of
  80 characters, stripped of control characters, quotes and angle brackets, and listed last inside a fenced block
  that the prompt labels as untrusted data. The error text of a failed turn is treated the same way.
- **A worktree and a branch per run.** The agent works in `<stateDir>/runs/<run>/repo` on `aex/<agent>/<run>`.
  Your checkout and the base branch are untouched, nothing is pushed, and merging stays a human step.
- **A deny list in the run's settings:** `git push`, `reset --hard`, `checkout`, `switch`, `branch -D`, `worktree`,
  `rebase` and `clean`, plus `git` called with a global option before the verb (`-C`, `-c`, `--git-dir`,
  `--work-tree`), which would slip past the others. The rules match command prefixes, so they block the obvious
  ways out of the worktree; they are not a sandbox. The permission mode
  (`--permission-mode`, default `auto`) stays your choice, so pick it for what the repository can bear. Use a
  container or a separate OS user for code you don't trust.
- **Your own hooks stay out.** Turns run with `--setting-sources project,local` and the run's own settings, so your
  personal hooks and MCP servers don't run unattended.
- **Budgets.** A run stops when any of these runs out: its window, its turns, its turns per hour, or its spending
  cap. It also stops on the subscription's usage limit, without retrying, and after three failed turns in a row.
- **Grants.** Each run gets its own grant, revoked when the run stops.

## 6. Failure behaviour

| Failure | Behaviour |
|---|---|
| Hub down | Nodes report `degraded` and keep retrying. Every agent command fails with `503 hub_unavailable`. Nothing is queued on the Node and reported as sent |
| PostgreSQL down | Hub readiness fails and writes return errors. No in-memory queue reports success |
| Bad, forged or foreign credentials | `401`/`403` with a stable `code`, and the denial is **audited** with the claimed node, session and agent. A wrong admin token is audited with the client address and the route |
| Session ended or expired | `401 session_expired`. The bridge has to exchange its grant again |

## 7. Known limitations (pilot)

1. **Two Nodes under one OS account are not isolated from each other.** The demo runs Node A and Node B as
   the same user, so each could read the other's state directory. That setup validates *protocol*
   identity, not resistance to a malicious sibling process. Real isolation needs separate OS users,
   containers or machines (M3).
2. **Windows file permissions.** On Unix, secrets are written `0600` in a `0700` directory. On Windows they
   inherit the ACL of the state directory, which is normally inside the user's profile. Keep `.local/` out
   of shared or synced folders when using real credentials.
3. The admin token is a single shared operator secret. Per-operator identities and an audit UI come later.
   Its wrong-attempt limit is per client address and kept in memory: operators who reach the Hub through the
   same tunnel or proxy share one count, so a script with a stale token can lock them all out for up to a
   minute, and a Hub restart forgets the counts.
4. Rate limiting is a fixed window per node, and there are no per-agent quotas yet.
5. Message bodies are stored in plaintext in PostgreSQL. Encrypt the database volume or the host disk if
   that matters for your data.

## Reporting a vulnerability

Please open a private security advisory on the repository rather than a public issue.
