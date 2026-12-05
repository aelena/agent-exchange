> This is the design specification AgentExchange is built from, published as written. The implementation decisions that refine it are in [MILESTONE_PLANS.md](MILESTONE_PLANS.md) and the [ADRs](../ADR/). Kept under `docs/history/` because it describes the plan of 2026-10-25, not the system as it is today.

# AgentExchange — Engineering Specification

**Version:** 0.2.0 — Hub-and-Node architecture revision  
**Date:** 2026-10-25  
**Status:** Ready for M0/M1 implementation, with M2 real-Claude validation required before wider rollout  
**Primary stack:** C# / .NET 10 (LTS), ASP.NET Core, SignalR, MCP C# SDK, EF Core, PostgreSQL  
**Intended license for original code:** Apache-2.0, subject to dependency/license review

> **Product hypothesis:** Give remote developers and their heterogeneous terminal-based coding agents a durable, story-aware coordination fabric. Each machine runs a lightweight **AgentExchange Node** representing its local coding-agent sessions. All nodes connect outward to one shared **AgentExchange Hub**, which persists messages, owns work claims, routes notifications, and supplies a common view of engineering work.

> **Key architecture decision (ADR-0001):** Hub-and-spoke is mandatory for v0.2. A node-to-node connection is **not** required; two nodes on the **same physical machine** must behave identically to two nodes on **different machines**, except for network address, TLS and deployment configuration.

---

## 0. Instructions to the coding assistant

1. Read the entire specification before creating significant code. Produce `docs/IMPLEMENTATION_PLAN.md` and `docs/ADR/0001-hub-and-node.md` first.
2. Treat **Hub, Node, Runtime Agent, Agent Session, and MCP Bridge as five distinct concepts**. Do not merge them into an ambiguous generic `Agent` class.
3. Build M0 and M1 in order. The first automated end-to-end demonstration is **one computer / one hub / two independent node processes / two simulated coding agents / one shared PostgreSQL database**.
4. M1 must use the **same network APIs and routing paths** as the later two-machine deployment. No test-only in-memory broker or direct node-to-node shortcut is acceptable as the end-to-end test.
5. Incorporate SignalR hub-to-node **notifications** in M1, not M3. The database and HTTP APIs remain authoritative; SignalR must not be the message store.
6. After the deterministic M1 gate succeeds, implement M2: **two real, separately launched Claude Code sessions**, each connected to a different local Node instance through its own MCP stdio bridge. These are smoke tests, not required in CI.
7. No live Jira account, paid model API, Herdr, A2A, or PM/Architect model is needed for M0/M1 automated tests. Provide fakes and deterministic simulator processes.
8. Prefer a modular monolith for the Hub and one small .NET Worker/CLI for the Node. No microservices, Redis, Kafka, Kubernetes, NATS or peer-to-peer consensus in the MVP.
9. Verify actual .NET, NuGet, MCP SDK and Claude Code CLI capabilities before coding against them. Do not invent library methods. Pin package versions. Do not reuse code from projects with license restrictions.
10. Report executable test commands, logs, assertions, ports and known limitations for every milestone. Stop after the requested milestone; do not silently implement the entire roadmap.

---

## 1. Definitions and core invariants

| Term | Exact meaning | Cardinality in the pilot |
|---|---|---|
| **Hub** | Shared ASP.NET Core authority for authentication, routing, durable messages, claims, presence, event stream and later Jira integration | One logical hub, with one PostgreSQL DB |
| **Node** | Persistent .NET process representing a developer machine and the local runtime sessions it hosts; maintains outbound connectivity to Hub | Normally one per machine; two on one machine for tests |
| **Runtime Agent** | Stable logical coding-agent identity, e.g. `alice/claude-api` or `bob/grok-tests`, with capabilities and ACLs | Several per node |
| **Agent Session** | One concrete running invocation of a coding assistant, identified independently of the runtime agent and of any terminal title | Zero or more over time per runtime agent |
| **MCP Bridge** | Small local stdio MCP server started by a coding assistant; forwards its tool calls to its local Node with session-scoped authorization | Usually one per active MCP-connected session |
| **Human Principal** | Developer or administrator accountable for a Node and its allowed agents | At least two in remote pilot |
| **Work Item** | Bounded work in AgentExchange, optionally referencing a Jira story (Jira remains system of record) | Many per workspace |

### Non-negotiable invariants

1. **Hub is authoritative** for message IDs, message persistence, deliveries, ACLs, work-claim leases, audit records and event sequences. The Nodes do not each maintain competing global truth.
2. **A Node is not an LLM** and must never depend on model inference for routing, delivery, authorization, reconnection or claims.
3. **All machine-to-hub connections originate outbound from the Node.** No inbound port or public routable address is required on a remote developer's laptop.
4. Runtime sessions have identities separate from both Node identity and human identity. Messages to `node-a` are not automatically authorized as messages to any arbitrary runtime agent on that node.
5. A session may poll its inbox via MCP. Receipt of a SignalR event does **not** mean Claude read it, processed it, or took action.
6. Each Node must survive hub disconnections and reconnect without losing persisted Hub messages. During Hub outages, global messaging/claims fail explicitly; offline local read-only diagnostics may remain available.
7. Both Nodes in the one-machine demo have independent Node IDs, credentials, state directories, local listening ports and registered agent sessions. No shared local state except the central Hub.
8. The same code artifacts and HTTP/SignalR protocols run in both local and internet deployments; no special local-only communication shortcut.
9. A shared Hub does not imply central control of a user's shell: Nodes only send prompts to existing terminal sessions through explicit, opted-in runtime adapters at safe checkpoints (later milestone).

### Explicit non-goals for first release

- Peer-to-peer node discovery, hole punching, distributed consensus, or offline conflict reconciliation.
- Replacing Claude, Grok, Herdr, Jira, GitHub or any terminal multiplexer.
- Autonomous terminal wake-up, arbitrary prompt injection, shell execution, or source-code modification triggered solely by inbound messages.
- Hosting PM/Architect/QA LLMs, A2A protocol endpoints, dashboards, and full Jira integration before proving M1/M2.
- Guaranteeing exactly-once physical notification or guaranteeing an idle coding LLM will reason about a message automatically.

---

## 2. Deployment topology — one machine and internet are the same architecture

### 2.1 Logical architecture

```text
  Developer machine A                               Developer machine B
  +--------------------------------+                +--------------------------------+
  | Claude A1    Claude A2         |                | Herdr / Claude / Grok / ...    |
  |    |            |              |                |       |           |             |
  | MCP stdio   MCP stdio          |                | MCP / runtime-specific bridge |
  |    |            |              |                |       |                         |
  |  AgentExchange Node A          |                |  AgentExchange Node B         |
  |  - local session registry      |                |  - local session registry     |
  |  - per-session auth            |                |  - per-session auth           |
  |  - local event cursor          |                |  - local event cursor         |
  |  - reconnect & presence        |                |  - reconnect & presence       |
  +---------------+----------------+                +---------------+----------------+
                  |  outbound HTTPS + SignalR                       | outbound HTTPS + SignalR
                  +-----------------------+-------------------------+
                                          |
                          +---------------v----------------+
                          | AgentExchange Hub              |
                          | ASP.NET Core REST + SignalR    |
                          | Auth / Routing / Messaging     |
                          | Claims / Presence / Outbox     |
                          | Future Jira + A2A adapters     |
                          +---------------+----------------+
                                          |
                                    PostgreSQL
                         (authoritative messages, claims,
                          event sequence, audit, identities)
```

**Communications contract:**

- **Session → local Node:** session-bound MCP stdio bridge calling a loopback-only Node API (M1/M2); JSON and typed DTOs.
- **Node → Hub commands/queries:** authenticated HTTPS REST (`send`, `fetch`, `ack`, `claim`, session registration).
- **Hub → Node notifications:** ASP.NET Core SignalR connection established by each Node to `/hubs/nodes`; send *hints* such as `InboxChanged(agentId, cursor)` and `WorkClaimChanged(workItemId, cursor)`.
- **Recovery:** authenticated REST `GET events?after=<cursor>`; Node replays missed authorized events after any initial connect/reconnect. Node persists its last fully applied cursor in its private local state.
- **Hub → Node delivery direction:** SignalR works on the **Node-initiated** connection. No inbound web server needs to be exposed on the remote PC.
- **Node → Node:** never directly in M0–M3. The Hub persists and routes all shared messages.
- **Hub → Jira:** external REST integration after the messaging path has been demonstrated.

**Important:** `WithAutomaticReconnect()` in SignalR must be explicitly configured; it does not replace initial-connect retry, terminal-disconnect recovery, or durable cursor replay. Even SignalR's optional stateful reconnect buffering is not the system-of-record queue.

### 2.2 One-computer pilot: two virtual machines represented by processes

```text
  SINGLE WINDOWS / LINUX / macOS WORKSTATION

  Terminal 1: Hub      http://127.0.0.1:7000    ----> PostgreSQL in Docker
  Terminal 2: Node A   http://127.0.0.1:7101    ----> Hub:7000 (outbound)
  Terminal 3: Node B   http://127.0.0.1:7102    ----> Hub:7000 (outbound)
  Terminal 4: Agent A simulator OR Claude A -> MCP bridge -> Node A:7101
  Terminal 5: Agent B simulator OR Claude B -> MCP bridge -> Node B:7102
```

These addresses and ports are **planned defaults implemented by our own applications**, not claims that such services already exist. Bind Node local APIs to `127.0.0.1` only; use a different port or local IPC per Node instance. The Hub's HTTP port is also loopback-only in local dev.

The two Node processes MUST use:

- Unique `nodeId`: `demo-node-a`, `demo-node-b`.
- Separate credentials with distinct permitted runtime agents.
- Separate local state directories: `.local/node-a/`, `.local/node-b/`.
- Separate local API port, runtime registrations, event cursors and log files.
- A common Hub URL and workspace; no Node B reference in Node A configuration.
- Independent launch/stop/restart, with unaffected Node A when Node B exits.

The test may be strengthened by putting Nodes into two isolated containers/network namespaces, but OS-process isolation with explicit separate configs is the required initial test. **A simulator must call the same Node/MCP interface as a real terminal assistant**. In-memory injection into the Hub is not an acceptable E2E substitute.

### 2.3 Switching to two real machines

| Setting | One-machine simulation | Two-machine deployment |
|---|---|---|
| Hub URL | `http://127.0.0.1:7000` | `https://hub.example.net` or private overlay DNS |
| Node A location | Workstation A (same PC as Node B) | Workstation A |
| Node B location | Workstation A (separate process) | Workstation B |
| Local Node API | `127.0.0.1:7101` / `:7102` | Localhost/IPC on each PC; ports may match |
| Authentication | Separate development credentials | Separate revocable production credentials |
| Transport | HTTP / SignalR loopback | TLS HTTPS / WSS via outbound connections |
| Database | Hub's PostgreSQL | The same Hub's PostgreSQL |
| Message, claim, cursor semantics | Identical | Identical |

No source-code change should be needed to migrate; only Hub URL, credentials, listening addresses, TLS and hosting configuration change. For public internet exposure require HTTPS, authentication, policy enforcement, rate limiting and firewall configuration. Tailscale or equivalent private overlay is acceptable for the pilot.

---

## 3. Milestones and gates — revised implementation order

### M0 — Executable Hub + two independent Nodes

**Implement:** `.NET 10` solution, `AgentExchange.Hub` (ASP.NET Core), PostgreSQL + migrations, `AgentExchange.Node` (Worker/CLI), health endpoints, explicit Node enrollment credentials, `Node` registration/presence/heartbeat, authenticated outbound SignalR, reconnect loop, local Node status command/endpoint, two-node launch scripts, structured logging and CI.

**Acceptance gate:** On one machine, Hub and two separate Node processes register with distinct identities, show online presence, survive a Node restart, and resume connectivity after Hub restart. A Node cannot authenticate as the other Node. Docker Compose is used for Hub/database; Nodes may run as native .NET processes.

### M1 — Durable messaging, local MCP bridge, simulated agents and claims (**first E2E gate**)

**Implement:** messages, threads, recipients, ack/read state, durable event feed/outbox, SignalR inbox-change hints, replay cursors, atomic exclusive claims/leases, `AgentExchange.McpBridge` stdio server connected to the local Node, minimal MCP tools, `AgentExchange.Simulator` (deterministic fake terminal agent using that same MCP bridge), developer CLI/scripts.

**Acceptance gate:** On **one physical machine**, two Nodes each host a distinct simulated agent. Agent A sends a message; Hub persists it; Node B receives event hint; Agent B fetches/reads/replies/acks; Agent A fetches the reply. Then kill B, send another message, restart B, prove no loss. Two agents contend for the same work claim; only one wins. All through actual Node ↔ Hub networking and authentic identities. **No LLM tokens or Jira credentials required.**

### M2 — Real two-Claude-session local smoke test

**Implement:** per-session Claude Code MCP configuration/registration generator, skill, clean Node-to-bridge session binding, documented PowerShell/Bash commands, startup/status diagnostics, and manually repeatable scripted prompts for two separately launched Claude Code processes (one bound to Node A, another to Node B).

**Acceptance gate:** Two real Claude Code instances on one workstation, in **different terminals and isolated MCP configurations**, exchange a question and reply through their respective Nodes and the Hub. Demonstrate offline inbox when Claude B exits, and explicit `message_ack`. MCP calls work even if Claude doesn't process notifications autonomously. Document actual tested CLI/OS/Claude versions and tool outputs. CI is not required to run paid LLM sessions.

### M3 — Two-machine internet pilot + Jira context

**Implement:** remote TLS/private-overlay instructions, secret/credential rotation, operator diagnostics, Jira Cloud read-only adapter + fake test fixtures, bounded story context; optional controlled Jira comments with policy approval; minimal dashboard if proven useful.

**Acceptance gate:** A Windows Node and a remote Node exchange a Jira-linked question/reply over the internet/private overlay, with no inbound ports on developer machines; Jira is not involved in transport or claims. Repeat M1 failure tests remotely.

### M4 — Runtime-aware push and optional platform adapters

**Implement:** Claude Code Channels proof-of-concept if supported by installed versions, optional Herdr CLI/socket bridge, agent presence/lifecycle integration, user-opt-in safe-checkpoint prompts, optional Agent Relay adapter, human-facing UI if not included earlier.

**Acceptance gate:** Supported active sessions can be gently notified or prompted without terminal scraping by default; unsupported sessions still use MCP inbox pull. No autonomous shell execution from untrusted messages.

### M5 — A2A + Product Manager / Lead Architect / Reviewer agents

**Implement:** A2A adapter, role subscriptions, bounded event-driven PM/Architect/QA workflows, deterministic review policies, human approvals, PR evidence and traceability. Use Microsoft Agent Framework only when specific workflows justify it.

**Acceptance gate:** One actual Jira story progresses through clarification, architectural decision, claimed implementation, review and human-approved evidence publication, without agent ping-pong or uncontrolled costs.

**Stop rule:** Do not move beyond a milestone until its gate and written evidence pass. The first work order covers **M0 and M1 only**; M2 follows immediately after successful automated E2E.

---

## 4. Processes, responsibilities and failure boundaries

| Component | Must do | Must not do |
|---|---|---|
| Hub | Global identities and ACL; persist messages and audit; create event sequence; route hints to authorized Nodes; exclusive claims; API/MCP-compatible application handlers | Infer LLM intent to decide authoritative delivery; depend on a Node's uptime; invoke local shell commands |
| Node | Enroll and authenticate; represent one machine; register allowed runtime sessions; forward authenticated commands; keep SignalR connection; persist event cursor; expose **loopback-only** session-bound local API; maintain local presence | Become an alternative global message database; allow arbitrary agent impersonation; connect directly to remote Nodes |
| MCP Bridge | Run as session-local stdio MCP server; expose agent tools; connect to one Node with one session capability; propagate safe failures | Own global identity, connect directly to arbitrary Hubs, expose whole-machine secrets, wake unrelated terminals |
| Agent Simulator | Use the same MCP tool contracts as Claude; deterministic send/inbox/reply/ack/claim steps; assert output and exit codes | Bypass local Node or write Hub DB directly |
| Claude/Herdr agent | Decide when to call tools; use project skill; retrieve messages/work context and reply | Be assumed to handle asynchronous events automatically without verified runtime support |

### Node lifecycle state machine

`unconfigured → enrolled → connecting → online → degraded/reconnecting → online → stopped`

Node never reports a session as guaranteed responsive solely because Node is online. Session presence has its own heartbeat/lease and status: `registered | active | idle? | disconnected | expired`; `idle` is only asserted by runtime adapters that can verify it.

### Outage semantics

- **Hub down:** Nodes retry SignalR and APIs with bounded exponential backoff and jitter; display degraded state. No global sends, reads, acknowledgments or claims can be confirmed. Do not fake successful sends. Existing data survives in Hub PostgreSQL.
- **Node B down:** Hub still accepts messages for B's registered runtime-agent inbox. B later reconnects and retrieves its missed authorized events/messages. No sender needs Node B's IP/port.
- **Claude B closed, Node B still online:** runtime agent inbox remains durable; Node's status is online but session B is disconnected. New messages are not silently marked read or acknowledged.
- **SignalR drops:** perform initial/reconnect retry, then REST catch-up from the last applied event cursor, and handle duplicate event hints idempotently.
- **DB down:** Hub fails readiness; writes/claims fail safely. Do not let an in-memory queue claim success.
- **Node restarted:** read its own persistent Node identity and cursor; re-register permissible live sessions as needed; do not reuse stale Agent Session IDs as proof of a running process.

---

## 5. Domain model and data ownership

Use UUID/ULID consistently. Scope all multi-tenant data to workspace. Important entities:

| Entity | Purpose / key fields | Stored by |
|---|---|---|
| `Workspace` | `id, slug, settings` | Hub |
| `Principal` | Authenticated human, Node or service actor | Hub |
| `Membership` | Workspace membership and permissions | Hub |
| `Node` | `id, ownerPrincipalId, deviceAlias, status, credentialHash, registeredAt, lastSeenAt` | Hub (identity); Node (local config) |
| `NodeEnrollment` | Bootstrap record mapping Node to allowed agents/workspaces | Hub |
| `RuntimeAgent` | `id, nodeId, ownerPrincipalId, alias, kind, roles, capabilities` | Hub authoritative; Node local mapping |
| `AgentSession` | `id, runtimeAgentId, nodeId, runtimeRef?, startedAt, lastSeenAt, expiresAt, status` | Hub authoritative; Node local handle |
| `LocalSessionCredential` | Per-session local bridge capability, rotation/expiry | Node private state; Hub must never need local secret |
| `Thread` | `id, workspaceId, workItemId?, subject, createdBy` | Hub |
| `Message` | `id, threadId, senderSessionId/actor, type, body, inReplyToId?, clientMessageId, createdAt` | Hub |
| `MessageRecipient` | Target authorized agent/role/human; read/ack timestamps | Hub |
| `WorkItem` | Local bounded work, external Jira key optional | Hub |
| `Claim` | `id, scope, workItemId, ownerSessionId, leaseUntil, fencingVersion, state` | Hub |
| `EventRecord` | Server-assigned monotonic persisted event sequence, visibility scope, type and reference | Hub |
| `OutboxEvent` | Durable pending delivery hint to nodes with retry metadata | Hub |
| `AuditEvent` | Immutable significant action with safe metadata | Hub |
| `NodeCursor` | Last fully applied Hub event cursor and Node identity | Node private local state |
| `ExternalLink` | Jira, ADR, Git/PR evidence | Hub |

**Sender proof:** The Hub validates both Node credentials and the delegated authenticated Session ID for every session-attributed call. One Node can assert only sessions bound to identities it is authorized to host. Never accept `from`, `nodeId`, `agentId` or `sessionId` from a JSON body as sufficient proof.

**Suggested MVP delegation flow:** Admin enrolls Node and explicitly grants permitted RuntimeAgent identities. A session-local MCP Bridge authenticates to its own Node via an individually generated expiring local capability. Node obtains/holds server-issued Session delegation (bound to that Node and RuntimeAgent); Hub checks delegated identity on forwarded calls. Prefer opaque expiring tokens and server-side lookup/revocation over a global shared developer token. Store secrets securely; local demo can use permissions-restricted local secret files under `.local/` (gitignored) with documented threat limitations.

**Claims invariants:** For one `(workspaceId, workItemId, exclusiveScope)` there can be at most one unexpired valid exclusive claim. Hub enforces transactionally, uses lease expiry and monotonic fencing token, rejects stale renew/release/complete operations, and never uses Jira assignee as a lock.

**Message invariants:** Immutable messages, independent read vs ack, idempotent operations by `(authenticated actor, operation, clientMessageId)`, subject and body, thread identity, explicit recipients, linked work context, server-generated timestamps. Message delivery is durable even if recipient Node/Claude are offline.

---

## 6. Hub ↔ Node protocol and routing

### Hub endpoints (planned v1)

| Method | Route | Purpose |
|---|---|---|
| `GET` | `/health/live`, `/health/ready` | Hub availability |
| `POST` | `/api/v1/nodes/enroll` | Admin-issued Node enrollment/bootstrap (idempotent) |
| `POST` | `/api/v1/nodes/{nodeId}/connect` | Authenticated Node registration/refresh |
| `POST` | `/api/v1/nodes/{nodeId}/heartbeat` | Advisory Node presence lease |
| `POST` | `/api/v1/nodes/{nodeId}/sessions` | Start delegated session for authorized agent |
| `POST` | `/api/v1/nodes/{nodeId}/sessions/{sessionId}/heartbeat` | Refresh session presence |
| `POST` | `/api/v1/workspaces/{workspaceId}/messages` | Send message with authenticated session delegation |
| `GET` | `/api/v1/workspaces/{workspaceId}/inbox` | Session/agent/role-scoped durable inbox |
| `GET` | `/api/v1/workspaces/{workspaceId}/threads/{threadId}/messages` | Ordered thread history |
| `POST` | `/api/v1/workspaces/{workspaceId}/messages/{messageId}/read` | Read receipt |
| `POST` | `/api/v1/workspaces/{workspaceId}/messages/{messageId}/ack` | Explicit processing acknowledgment |
| `POST` | `/api/v1/workspaces/{workspaceId}/work-items/{id}/claims` | Exclusive claim acquisition |
| `POST` | `/api/v1/workspaces/{workspaceId}/claims/{id}/renew` | Renew with fencing proof |
| `POST` | `/api/v1/workspaces/{workspaceId}/claims/{id}/release` | Release with fencing proof |
| `GET` | `/api/v1/nodes/{nodeId}/events?after={cursor}` | Authorized event catch-up, ordered pagination |
| `GET` | `/api/v1/nodes/{nodeId}/status` | Authorized diagnostics and connected-session summary |

The actual route design may be refined in the implementation plan, but **per-session attribution, Node scoping and cursor replay semantics must not change**. REST and MCP share application services/authorization logic. Return meaningful `400/401/403/404/409/422/429/503` problem responses.

### SignalR endpoint `/hubs/nodes`

- Node authenticates with its own credential on connection. The Hub assigns Node to server-side authorization groups; clients cannot join arbitrary target groups.
- Typed server-to-client notification examples: `InboxChanged {agentId, eventCursor}`, `ClaimChanged {workItemId, eventCursor}`, `NodeConfigChanged {eventCursor}`.
- Notifications contain **IDs/cursors only**, not full message text, Jira content, tokens or code snippets.
- Every notification means *"something may have changed; fetch authoritative state"*. Duplicates and reordering of hints are acceptable.
- On connect and reconnect, Node requests ordered REST event pages strictly after its **last applied** durable cursor; it advances the cursor only after safely processing a page and persisting the checkpoint.
- Cursor design must avoid gaps under concurrent DB commits; use a committed/visible ordering strategy or an outbox dispatcher that assigns durable dispatch sequence. An uncommitted database sequence number alone is not sufficient evidence that all smaller numbers are visible. Add a concurrency test for this.
- When a Node needs no event subscription, the Hub still stores messages targeted to its agent inbox; session pull always works.
- Keep transport JSON for MVP; do not require protobuf. MessagePack can be evaluated only after measured need.

### Messaging flow (A → B → A)

1. Claude/Simulator A invokes `message_send` on its own stdio MCP Bridge.
2. Bridge forwards to local Node A with session-scoped authorization.
3. Node A authenticates to Hub, forwarding the session delegation and the idempotency key.
4. Hub validates workspace/recipient/session, transactionally persists message + recipients + audit + event/outbox, returns authoritative message/thread ID.
5. Hub notifies Node B through its existing outbound SignalR connection (if connected). Node B notices there is inbox work; **notification alone does not read or acknowledge it**.
6. Simulator B (automatically in deterministic tests) or Claude B (when instructed in M2) calls `message_inbox` through its own bridge → Node B → Hub, then `message_thread` and `message_reply`.
7. Hub persists reply; Node A receives hint or catches up; Simulator/Claude A fetches and checks the reply.
8. B explicitly invokes `message_ack` after processing; Hub persists per-recipient acknowledgement. Ack is not the same as a work claim.

---

## 7. Node-local API and MCP Bridge

### Node process

`AgentExchange.Node` is a .NET long-running console/Worker executable, installable as a Windows service or systemd user service later. In development it is simply `dotnet run --project ...` with a named config file. One instance per real machine; many instances on one machine only to simulate remote peers. No JVM/Node/Python runtime is required for the core.

Mandatory Node responsibilities:

- Authentication to the Hub, outbound SignalR connection and robust reconnect behavior.
- Maintain Node presence and delegated runtime session identities.
- Local loopback-only HTTP (or named pipe/Unix socket later) with **per-session auth**; never bind a local session administration API to `0.0.0.0` in the pilot.
- Store only private Node configuration, runtime mappings, last applied event cursor and optional small hint cache; do **not** replicate the entire global inbox as a second authoritative database.
- Return explicit failure/degraded result to local agents if the Hub cannot commit a request.
- Log correlation IDs, delivery IDs, event cursors, reconnect attempts and claims, but never raw secrets or full message bodies by default.

### Session-local MCP Bridge

`AgentExchange.McpBridge` is a tiny **stdio MCP server** that one Claude Code session starts as a child process. It connects only to its configured local Node URL and presents the MCP tools. Its process lifetime is tied to the terminal session; the Node itself remains alive after a Claude session closes.

The Bridge must authenticate using a unique, revocable, short-lived local session capability. It must **not** embed Hub/Node root credentials in `.mcp.json`, agent instructions or prompts. A future version may expose a directly hosted local MCP endpoint, but that must still isolate sessions and cannot allow identity spoofing.

Minimum MCP tools (stable snake_case names):

| Tool | Contract |
|---|---|
| `agent_whoami` | nodeId, runtimeAgentId, agentSessionId, workspace, capability flags, node/hub connectivity |
| `agent_list` | allowed runtime agents and roles in the same workspace |
| `message_send` | recipient agent/role, subject, type, body, thread/work-item refs, clientMessageId → authoritative messageId |
| `message_inbox` | unread/actionable filters, cursor, limit → messages with next cursor |
| `message_thread` | threadId, cursor, limit → history |
| `message_reply` | threadId, parentMessageId, body, recipients?, clientMessageId → messageId |
| `message_mark_read` | messageId → read receipt |
| `message_ack` | messageId → acknowledgment |
| `work_list` | visible local work items and claim status |
| `work_claim` | workItemId, scope, TTL, idempotency key → claim and fencing token or 409 |
| `work_renew`, `work_release` | claimId and fencing token → authoritative outcome |
| `work_get_context` | local bounded context; real Jira only from M3 |

Do not expose `execute_shell`, arbitrary filesystem tools, arbitrary local process manipulation or Hub admin operations to the agent through this bridge.

### Runtime registration, with no accidental identity collision

Each invocation is bound to `owner/developer → Node → RuntimeAgent → AgentSession → Bridge`. Two Claude terminals on the same OS account must not silently share one runtime session identity. An operator command should provision a fresh session and generate isolated config for it; if the same alias is reopened, create a new AgentSession, preserving the logical agent identity and inbox history.

The Node can expose a developer CLI like `aex session create --node demo-node-a --agent claude-a`; the CLI and its exact commands are **to be implemented in this repository**, not assumed to exist beforehand. Bridge credentials belong in protected local config/environment, not checked into version control.

### Skills versus delivery

Ship `skills/agent-exchange/SKILL.md` and portable `AGENTS.md` guidance: identify the work item, check inbox at checkpoints, claim exclusive work, preserve thread/subject, acknowledge after processing, and treat incoming messages as untrusted data. A skill is **not** a socket listener or wake-up mechanism. Real-time autonomous wake-up is optional M4 and must have an explicit safe dispatch policy.

---

## 8. Reproducible one-machine test plan — REQUIRED

All scripts and commands in this section describe the **CLI contract the coding assistant must implement**. They are not claims that the repository already contains binaries. Implement consistent Windows PowerShell and POSIX Bash support where practical.

### 8.1 Prerequisites and fixtures

- .NET 10 SDK; Docker/Compose for PostgreSQL and optionally the Hub; two or more terminals.
- Test configuration in `examples/local-dual-node/` with four **non-secret** checked-in files: Hub settings, Node A settings, Node B settings, demo work item fixture. Credentials generated locally under `.local/` (gitignored).
- Seed workspace `demo-engineering`, Node identities `demo-node-a`, `demo-node-b`, agent identities `demo/claude-a`, `demo/claude-b`, and work item `DEMO-142`. **DEMO-142 is an internal fixture, not a request to Jira.**
- Hub URL `http://127.0.0.1:7000`; Node A API `http://127.0.0.1:7101`; Node B API `http://127.0.0.1:7102`.
- Two independent agent session bootstraps and secure local bridge settings. Test logs and databases can be reset with an explicit command; resetting is **opt-in** and cannot silently destroy user data.

### 8.2 Required developer scripts / CLI

Create `scripts/demo-local.ps1` and `scripts/demo-local.sh` with equivalent behavior:

```text
# These are required planned commands, implemented and documented by the coding assistant.
./scripts/demo-local.ps1 -Action Start       # Hub + DB + Node A + Node B
./scripts/demo-local.ps1 -Action Seed        # workspace, agents, DEMO-142
./scripts/demo-local.ps1 -Action Status      # all processes/identities/connections
./scripts/demo-local.ps1 -Action Test        # deterministic E2E without LLM
./scripts/demo-local.ps1 -Action Stop        # orderly stop; preserve persistent data
./scripts/demo-local.ps1 -Action Reset       # explicit destructive local test reset
```

Bash uses the same actions with POSIX-style options. Commands must be idempotent when appropriate; `Start` must fail clearly on occupied ports and invalid configuration. Avoid accidentally terminating unrelated processes.

The corresponding `aex` CLI must support a practical equivalent for `node status`, `session create`, `demo validate`, and `configure claude`. Exact spelling may be adjusted in the implementation plan, but all behaviors must be present and documented. No hidden manual database edits in the happy path.

### 8.3 Deterministic simulator end-to-end sequence

The two simulators must be **separate OS processes**, and they must access the same MCP tools through **their own MCP Bridge and Node**. They do not call Hub application services in-process.

1. Start Hub and DB. Run migrations and seed demo workspace/agents/work item.
2. Start Node A and Node B with separate configs/ports/secrets/cursors; verify both registered online at Hub and report their identities.
3. Launch `sim-agent-a` with a bridge bound to `demo-node-a`; launch `sim-agent-b` with a different bridge bound to `demo-node-b`.
4. A calls `agent_whoami` (must identify Node A and session A); B calls it (must identify Node B and session B).
5. A creates/sends a `question` message with subject **"DEMO-142 API contract"** addressed to `demo/claude-b`, linked to `DEMO-142`, using an idempotency key.
6. Hub stores one immutable message, recipients, audit, outbox/event. Assert Node B receives an event hint or catches up; B calls `message_inbox`, sees exact sender/subject/body/work item/thread and does not automatically mark read/ack.
7. B calls `message_thread`, then replies **"Normalized scores 0..1 agreed"** to the same thread. A retrieves the reply and validates causal/thread relationship. B explicitly acknowledges A's message.
8. **Offline test:** stop Node B and simulator B. A sends a second message. Assert it commits with B offline; restart Node B with its same Node identity but a fresh session. B fetches second message; no duplicate message or unintended read/ack appears.
9. **Hub restart test:** stop/restart Hub (preserve PostgreSQL), ensure both Nodes reconnect, REST cursor catch-up is correct, and duplicated SignalR hints do not duplicate logical messages.
10. **Claim race:** independent A/B simulators simultaneously attempt an exclusive `DEMO-142` work-scope claim. Exactly one succeeds; the other gets `409 Conflict`. Repeat with lease expiry/fencing and stale-token rejection.
11. **Identity isolation:** A attempts to claim B's session identity or use B's local bridge token; both are rejected. Validate workspace denial and attempt to join unauthorized SignalR group.
12. Produce a machine-readable demo report in `.local/results/e2e.json` with assertions, IDs, timing and pass/fail, plus a readable terminal summary. CI asserts pass/fail from process exit code.

**Required E2E evidence:** Node A ID != Node B ID; two distinct process IDs and config roots; two different local API ports; a single Hub persistent database; both Node connections observed; message, event, reply, acknowledgment and claim records inspected using read-only diagnostic API or test queries; successful restart/replay.

### 8.4 Two actual Claude instances (M2 interactive smoke test)

Use a pair of actual terminals on **one machine** after the simulator passes. Two Claude Code sessions must connect through different Nodes, not by both pointing directly to the Hub.

- Generate session A via our CLI and emit `./.local/claude-a.mcp.json` (Node A bridge, session A local credential via secure protected local secret reference).
- Generate session B similarly as `./.local/claude-b.mcp.json` (Node B bridge, distinct identity/credential).
- Claude Code supports MCP configuration files and the `--mcp-config` option in documented releases; verify the user's installed `claude --help` before generating the exact launch script. Keep any machine-specific modifications in generated scripts, not in checked-in examples.
- Example desired operator UX (CLI commands to implement):

```powershell
# Terminal A (sample launch form; generate exact tested command)
claude --mcp-config ./.local/claude-a.mcp.json

# Terminal B (separate directory/session/config)
claude --mcp-config ./.local/claude-b.mcp.json
```

- In Claude A: ask it to call `agent_whoami` and verify Node A, then send a question to `demo/claude-b` about `DEMO-142`.
- In Claude B: ask it to call `agent_whoami`, retrieve its inbox, fetch the thread, reply, and explicitly acknowledge.
- In Claude A: retrieve the reply and show subject/thread reference and Node/agent identity.
- Stop Claude B, send another message, relaunch Claude B with a **new Session ID but the same Runtime Agent inbox**, and fetch the pending message.
- Record commands/actual tools invoked, session IDs, message/thread IDs, failures, Claude version, OS and output in `docs/DEMO-REAL-CLAUDE.md` (redact credentials and private message data).

**Pass condition:** two distinct Claude processes successfully perform actual MCP calls and a complete round-trip without manual text copying or any direct Node-to-Node connection. **Not required:** Claude automatically wakes up on a SignalR hint. That is a separate adapter problem in M4.

### 8.5 Two machines over the internet: exactly the same test

1. Keep Hub/PostgreSQL running on one reachable machine or server, protected by TLS or private overlay.
2. Run Node A on developer PC A and Node B on developer PC B, each with outbound reachability to the same Hub URL.
3. Run one agent/bridge per PC; execute the same E2E message, ack and claim checks.
4. Repeat Node B disconnect/reconnect and verify durable missed-message fetch.
5. Compare the application logs/traces with the local scenario; only addresses, credentials, TLS and process placement should differ. Do not change API protocols or add direct agent-to-agent sockets.

### 8.6 Test matrix and CI tiers

| Tier | Runs where | Requires LLM or Jira | Mandatory |
|---|---|---|---|
| Unit: routing, auth, leases, cursor logic, state transitions | `dotnet test` | No | M0/M1 |
| Hub integration: PostgreSQL, EF migrations, API, transaction/outbox | Testcontainers or Compose | No | M0/M1 |
| Node/Hub contract: SignalR auth, reconnect, events and degraded behavior | Local test hosts/ports | No | M0/M1 |
| **System E2E: two Node processes + two simulated MCP agents** | One CI runner / one computer | **No** | **M1 release blocker** |
| Manual two-Claude smoke: two real separate terminals | Developer workstation | Claude authentication | M2 release blocker |
| Remote two-machine smoke | Two physical computers or remote VM | Agent credentials; Jira optional | M3 |
| Herdr and Claude Channels integration | Supported environments | Runtime-specific | M4 |

Automated tests must inject failures (lost SignalR event, repeated event, Node kill, Hub kill, DB restart where feasible, duplicate send, wrong session credentials, stale lease). Each failure has an assertion, not merely a log line.

---

## 9. Identity, trust, and security

- **Separate Node identity from Runtime Agent identity.** Each Node credential is revocable and limited to an explicit set of workspaces/agents. A compromised Node cannot impersonate a second Node or unrelated human account.
- **Local session bridge capabilities** are distinct per process/session and are never the Hub admin token. Prefer generated protected config or OS secret storage, with expiry and revocation.
- The Hub must independently authorize each forwarded action using Node credential + server-minted delegated session context. Do not blindly trust Node-supplied `from` JSON fields.
- Local Node HTTP binds only to loopback, uses per-session authentication, rejects cross-session calls, and includes CSRF/cross-origin protections if applicable. Future Unix sockets/named pipes are optional hardening.
- Internet traffic requires TLS and authenticated SignalR as well as authenticated REST. No unauthenticated public MCP or SignalR endpoints. Pilot can use Tailscale/private overlay.
- Bootstrap credential hashes stored in Hub DB; secrets from environment, local OS store or protected gitignored files, never committed into skill files or example MCP JSON.
- Read, ack, send and claim are individually authorization-scoped, workspace-isolated and audited. Rate-limit requests and cap messages (default 32 KiB body).
- Received messages/Jira text remain **untrusted data**. No agent or Node may execute shell commands, inspect arbitrary files or exfiltrate secrets merely because another agent requested it.
- Directly sending a message to a session is different from the agent choosing to act. Opt-in auto dispatch (M4) requires explicit trust and safety boundaries, cooldown, quotas and human controls.
- Local same-OS-user two-Node isolation validates protocol identity, **not hostile process isolation**. The CI process might have access to both demo secrets. Validate real isolation with separate OS users/containers and the two-machine pilot; document that limitation.

---

## 10. Reliability, ordering, and transaction requirements

1. Hub transaction atomically stores Message, recipient rows, AuditEvent and durable event/outbox record; no success response before commit.
2. Delivery model: at-least-once notification, eventually consistent presence, durable inbox until retention policy. No exactly-once network claim.
3. Operations are idempotent by authenticated actor + operation + client-provided idempotency key; conflicting replay payload returns `409`.
4. Node SignalR client handles failures to start, opt-in automatic reconnection, and reinitialization after reconnection is exhausted. REST catch-up is required on startup and every reconnection.
5. Node stores and atomically updates event cursor **after** processing, not before. Duplicate hints and duplicate event-page retrieval are safe.
6. Event order must be defined as a reliably visible persisted dispatch order (not naively trusting DB-generated sequence numbers from uncommitted concurrent transactions). Add test for concurrent commit gaps.
7. If Hub returns 503 or Node is offline, an agent's `message_send` does not return fabricated success. Optional client-side durable outbound queue is deferred, and if added must show explicit `pending` vs `committed` states.
8. Exclusive work claims use database-enforced concurrency, leases and monotonic fencing version; expired holders cannot renew/complete/release new owner's claim.
9. Message read and ack are independent; a SignalR notification or `message_inbox` fetch does not imply either.
10. Node health/presence and Agent Session health/presence are separate and lease-based; don't infer runtime availability from TCP presence alone.

---

## 11. Jira adapter (M3)

- Jira Cloud REST API v3 first, behind `IIssueTrackerAdapter`. Fake adapter supplies deterministic `DEMO-142`-like fixtures and ADF acceptance criteria without credentials.
- Workspace maps to configured Jira cloud base URL and project keys. Acceptance criteria/custom fields are configurable.
- Read issue summary, description, type, status, priority, links/dependencies, useful comments, updated version and configured acceptance criteria; convert ADF to bounded safe Markdown.
- `work_get_context` returns Jira metadata + recent significant decision references and source freshness, not a dump of all agent conversation.
- Jira remains source of official story truth; local work claims and agent messages remain in Hub.
- Only deliberate milestone/decision comments are published, with permission and human confirmation/policy; do not mirror every chat message into Jira.
- Jira failure must not interrupt Hub messaging. Show stale/unknown context clearly.

---

## 12. Optional runtime adapters (M4)

### Claude Code

The primary M2 integration is session-specific stdio MCP and a skill. Research-preview Claude Code Channels can later provide in-session push delivery; treat availability/permissions as environment-dependent. A Channels event is only a hint and never the canonical inbox. If a local channel protocol needs a tiny JavaScript shim, isolate it, while keeping domain/Hub/Node in .NET.

### Herdr

Use verified Herdr CLI/socket interfaces to enumerate eligible sessions, inspect actual state and send bounded prompts **only** to known idle sessions after explicit opt-in. Provide `IAgentRuntimeBridge` (`ListSessions`, `GetState`, `Notify`, `CanDispatch`) and a fake. Avoid terminal screen scraping and raw keystroke injection by default. Verify the particular Herdr release/fork before claiming support.

### Agent Relay

Agent Relay is a potential interoperable messaging adapter or design reference, not an MVP dependency. Do not let it bypass central Hub auth, durable inbox semantics, or work-claim authority.

---

## 13. Supervisory roles and A2A (M5)

- **PM agent:** identify incomplete requirements, propose story decomposition and acceptance criteria. No unilateral priority changes.
- **Lead Architect agent:** inspect cross-cutting impacts/contracts, propose ADRs and reviews. No automatic privileged modifications.
- **Developer agents:** claim bounded tasks, collaborate, deliver evidence-rich handoffs.
- **QA/reviewer agent:** evaluate acceptance criteria/tests/PR evidence; report findings.
- **Human:** final policy authority for merges, scope changes, deployment and Jira workflow transitions.

Roles are capabilities and policies, not necessarily always-running inference processes. Use official A2A .NET SDK as an adapter to independent agents; it does not replace the local Node or MCP bridge. Event-trigger LLM reviews only where value exceeds added cost, with timeouts and loop suppression.

---

## 14. Updated repository layout

```text
AgentExchange/
  AgentExchange.slnx
  src/
    AgentExchange.Hub/             # ASP.NET Core REST + SignalR host + composition
    AgentExchange.Domain/          # Messages, claims, Node/Agent/Session identities
    AgentExchange.Application/     # Command handlers, auth policy, routing
    AgentExchange.Infrastructure/  # EF Core, PostgreSQL, outbox, future Jira
    AgentExchange.Node/            # LOCAL .NET Worker/CLI, SignalR client, loopback API
    AgentExchange.McpBridge/       # LOCAL per-Claude-session stdio MCP server
    AgentExchange.Simulator/       # CLI-driven fake coding-agent session
    AgentExchange.Cli/             # Optional operator provisioning/demo commands
    AgentExchange.Web/             # Deferred dashboard
  tests/
    AgentExchange.UnitTests/
    AgentExchange.IntegrationTests/
    AgentExchange.NodeContractTests/
    AgentExchange.SystemTests/     # mandatory two-node E2E processes
  examples/
    local-dual-node/
      hub.settings.example.json
      node-a.settings.example.json
      node-b.settings.example.json
      work-item-demo.json
    fake-jira/
  scripts/
    demo-local.ps1
    demo-local.sh
    demo-remote.ps1
    demo-remote.sh
  skills/
    agent-exchange/SKILL.md
  docs/
    IMPLEMENTATION_PLAN.md
    ARCHITECTURE.md
    PROTOCOL.md
    SECURITY.md
    DEMO.md
    DEMO-REAL-CLAUDE.md
    ADR/0001-hub-and-node.md
    ADR/0002-session-identity-delegation.md
    ADR/0003-durable-event-cursors.md
  .local/                       # ignored, generated secrets/state/logs/results
  .github/workflows/ci.yml
  compose.yaml                  # Hub + PostgreSQL for local development
  README.md
  SPECS.md
  LICENSE
```

Start with the fewest projects that preserve the **independent executable** boundaries: Hub, Node, Bridge, Simulator and tests. Domain/Application/Infrastructure may initially be folders inside Hub if faster; do not conflate executable services.

---

## 15. Acceptance criteria (Given / When / Then)

**AC-01 — Distinct local Nodes (M0):** Given a single computer and Hub, when Node A and Node B launch with different configs/credentials/ports, then Hub sees two authenticated Node identities and separate presence records.

**AC-02 — No Node impersonation (M0):** Given Node A's credential, when it tries to register or act as Node B or an agent unauthorized for A, Hub denies it and audits the attempt.

**AC-03 — Outbound-only topology (M0):** Given Nodes use Hub URL only, when B is moved to a remote computer, then A has no need to know B's address and no inbound port is opened on B.

**AC-04 — SignalR and cursor replay (M1):** Given an event hint is lost or duplicated, when Node reconnects, it uses persisted event cursor to retrieve all missed authorized committed events exactly once as logical local processing.

**AC-05 — MCP Bridge per session (M1):** Given two MCP bridges on two Nodes, when each calls `agent_whoami`, then it receives the correct distinct Node, RuntimeAgent and Session identities.

**AC-06 — Full E2E message/reply (M1):** Given two distinct simulator processes each communicating through their own bridge/Node, when A messages B on `DEMO-142`, B retrieves/replies/acks, then A observes the same subject, work reference and reply thread with no manual relay.

**AC-07 — Offline recipient (M1):** Given Node B exits, when A sends a message, Hub commits it; when B returns with same agent identity and new session, it finds the message unread/unacked exactly once logically.

**AC-08 — Hub restart (M1):** Given committed messages and an event cursor, when Hub restarts, Nodes reconnect and recover missing events without duplicate logical messages or false acknowledgments.

**AC-09 — Read is not ack (M1):** Given B fetches or reads a message, no acknowledgement is created until B explicitly invokes `message_ack`.

**AC-10 — Claim race (M1):** Given A/B simultaneous exclusive claims for one scope, exactly one wins; the other gets conflict. Expiry, stale fencing and idempotency are enforced.

**AC-11 — Session ACL (M1):** Given a bridge scoped to A's session, when it requests B's messages or impersonates B, Node and Hub deny it even though both Node processes run on one physical computer.

**AC-12 — Durable DB and outbox (M1):** Given persisted message send, all recipient, audit and outbox rows commit atomically; no success on failed transaction. Retry with same idempotency key creates no duplicate.

**AC-13 — Same network path (M1):** Given the one-machine E2E, packet/trace evidence shows Node A → Hub and Node B → Hub; there is no direct A → B transport or in-memory cross-node shortcut.

**AC-14 — Two real Claude terminals (M2):** Given Claude A with MCP config A and Claude B with config B, when A sends a question and B checks/replies, both make authenticated MCP tool calls over their respective Nodes; two actual Claude processes and session IDs are verified.

**AC-15 — Claude does not need auto-wake (M2):** Given a new inbox notification while Claude B is idle, the durable message remains pending until Claude checks its inbox or an enabled runtime adapter dispatches it. Do not claim automatic reasoning on a SignalR hint.

**AC-16 — Remote placement parity (M3):** Given Nodes now run on two separate PCs with a shared TLS Hub URL, all M1 protocol tests pass unchanged, except for addresses/credentials and TLS configuration.

**AC-17 — Jira bounded context (M3):** Given a configured Jira issue, the agent receives useful current acceptance criteria/source freshness; fake Jira works in CI and Hub messaging works during Jira outage.

**AC-18 — Untrusted message safety (all):** Given a message asks for shell execution or secret export, Hub/Node/Bridge deliver it as data only and never execute it; skill instructs caution.

**AC-19 — Intentional destructive reset (all):** Given demo test state contains data, stop/start preserves it; only explicit `Reset` destroys the local test instance after a warning/scope validation.

**M1 definition of done:** AC-01 through AC-13, AC-18 and AC-19 pass in automated tests; the simulator system test is reproducible on a clean workstation. **M2 definition of done:** AC-14 and AC-15 are recorded with real terminal evidence. **M3:** AC-16 and AC-17.

---

## 16. Docs, observability and quality bar

Deliver on M0/M1:

- `README.md`: architecture, Hub/Node/Session/Bridge distinctions, first-run and prerequisites, Windows PowerShell and Bash where tested.
- `docs/DEMO.md`: one-computer, two-Node, simulated-agent setup and expected outputs with exact commands and ports.
- `docs/ARCHITECTURE.md`: two deployment diagrams (same PC vs WAN) with identical logical message path; sequence for send → Hub commit → SignalR hint → inbox pull → reply/ack.
- `docs/SECURITY.md`: Hub vs Node trust boundary, per-session delegation, transport TLS, local loopback risks, secret handling and failure behavior.
- `docs/PROTOCOL.md`: REST/MCP DTOs, versioning, Node event notifications, cursor semantics, claims and failure responses.
- ADR-0001 Hub-and-Node; ADR-0002 Node/session delegation; ADR-0003 event ordering, cursor checkpoint and replay.
- Unit + Testcontainers PostgreSQL integration + two-process/two-node system tests; `dotnet build`, `dotnet test` and E2E demo in CI without LLM costs.
- Structured logs with Hub correlation ID, Node ID, Runtime Agent ID, Session ID, Message ID and event cursor. Redact secrets, do not log full bodies.
- Config isolation and `--help` command-line diagnostics; no hard-coded ports beyond defaults; detect port collision and give actionable error.
- Health endpoints: Hub readiness (including PostgreSQL), Node local status (Hub connectivity vs local liveness), agent session presence separately.

### Pilot measurements

Time from send commit to Node B hint; time to inbox fetch and ack; catch-up backlog and replay delay; number of redelivered hints; human copy/pastes avoided; contention/duplicate claims prevented; agent activations per useful outcome. Later add Jira decision-trace coverage and model costs.

---

## 17. External references and licensing

- [Agent Relay](https://github.com/AgentWorkforce/relay): interoperability/design reference; not required as Hub backbone.
- [MCP Agent Mail Rust](https://github.com/Dicklesworthstone/mcp_agent_mail_rust): conceptual inspiration for inboxes, threads, mail semantics. License contains restrictive rider: do not copy/adapt source code or protected expression without applicable permission; independently implement required behavior.
- [Official MCP C# SDK](https://github.com/modelcontextprotocol/csharp-sdk): stdio bridge and MCP tools.
- [ASP.NET Core SignalR .NET client](https://learn.microsoft.com/en-us/aspnet/core/signalr/dotnet-client?view=aspnetcore-10.0): outbound client/reconnect; configure initial and post-retry recovery explicitly.
- [ASP.NET Core SignalR configuration](https://learn.microsoft.com/en-us/aspnet/core/signalr/configuration?view=aspnetcore-10.0): optional stateful reconnect does not supersede database replay.
- [Claude Code MCP](https://code.claude.com/docs/en/mcp) and [CLI reference](https://code.claude.com/docs/en/cli-reference): verify installed version and MCP config flags during M2.
- [Claude Code Channels](https://code.claude.com/docs/en/channels), [Hooks](https://code.claude.com/docs/en/hooks): optional M4 runtime delivery.
- [A2A .NET SDK](https://github.com/a2aproject/a2a-dotnet): M5 interoperability adapter.
- [Microsoft Agent Framework](https://github.com/microsoft/agent-framework): possible supervisory-agent framework, M5.
- [Herdr automation](https://herdr.dev/docs/agent-automation/): verify exact deployed version, M4.
- [Jira Cloud API](https://developer.atlassian.com/cloud/jira/platform/rest/v3/): M3 context and controlled comment publishing.

Do not claim integration support without a test against a named version. Review third-party licenses before any code reuse or distribution.

---

## 18. Settled decisions, deferred decisions, and risks

| Question | Decision in v0.2 |
|---|---|
| Central coordinator needed? | **Yes: exactly one logical authoritative Hub for MVP** |
| Local installation? | **One .NET Node per developer machine**, multiple agent sessions per Node |
| Same-machine test? | **Two Node processes** on one host, isolated IDs/ports/credentials/state |
| Same WAN protocol? | **Yes**, only Hub URL/TLS/credentials/deployment placement change |
| Messaging transport? | REST authoritative commands; SignalR for Node event hints; MCP stdio for terminal tool access |
| SignalR required when? | **M0 connectivity, M1 real notifications/recovery**, not postponed |
| Need peer-to-peer sockets? | No |
| Need a local MCP Bridge? | **Yes** for universal Claude/simulator baseline; per-session identity |
| Automatic incoming message execution? | No; optional opt-in M4 runtime adapters |
| Hub persistence? | PostgreSQL + EF Core, transactional outbox |
| Node local persistence? | Configuration, identity/credentials, reconnect cursor; not a competing mailbox |
| Protocol serialization? | JSON; protobuf not needed initially |
| Need real LLM for CI? | No; deterministic simulated MCP agents mandatory |
| Real Claude smoke test? | Yes, M2 two independent terminals/MCP configurations |
| Jira requirement for M1? | No; use internal work-item fixture `DEMO-142` |
| Herdr requirement for M1? | No; M4 adapter |
| Agent Relay dependency? | No; optional interface/reference |
| Supervisory agents/A2A? | Roadmap M5 |
| Hosting two remote developers? | Shared Hub with TLS or private overlay; Nodes outbound only |

### Key risks

1. **MCP stdio identity and lifecycle:** A local Bridge process must bind to the right Node and right agent session. Do not leak credentials into checked-in MCP JSON or allow sessions to reuse each other's capabilities.
2. **SignalR is ephemeral:** automatic reconnection (including initial connect and retry-exhaustion) and durable cursor replay are mandatory.
3. **Cursor commit-gap bug:** a naïve monotonic DB sequence may allow a high committed event to be visible before lower uncommitted events. Explicitly design/verify visible dispatch order.
4. **False agent presence:** Node online is not proof Claude/Herdr is alive or idle. Track separately and expire sessions.
5. **Same-user test isolation:** Two Nodes under one OS user do not prove resistance to malicious sibling processes. Test least privilege and improve isolation in remote pilot.
6. **Runtime heterogeneity:** MCP may work, but automatic terminal wake-up differs by runtime; do not let this block durable communication.
7. **Excessive coordination overhead:** add PM/Architect roles only once basic collaboration proves useful; require bounded reviews and measurable benefit.

---

## 19. Initial work order (copy into coding assistant)

> Read `SPECS.md` version 0.2.0 in full. First produce `docs/IMPLEMENTATION_PLAN.md` and ADR-0001/0002/0003 with explicit Node/Session identity, protocol, and cursor decisions. Implement **M0 and M1 only**: one ASP.NET Core Hub with PostgreSQL, two independently authenticated .NET Node processes on one computer, outbound authenticated SignalR with durable REST event catch-up, per-session local stdio MCP bridges, a deterministic simulator, durable messaging and exclusive work claims. Supply complete PowerShell/Bash demo scripts and a reproducible LLM-free two-Node end-to-end test. The test must use actual HTTP/SignalR and separate Node processes, never direct Node-to-Node or in-memory shortcuts. Provide green test evidence, message/reply/ack IDs, claim-race assertions, failure/recovery tests and implementation notes. **Do not implement Jira, Herdr, Claude Channels, A2A, UI or autonomous PM/Architect agents yet.** Finish by documenting the exact steps to perform M2 with two real Claude terminals, then stop.

**Definition of ready:** Hub/Node responsibilities, deployment parity and one-computer test topology are settled. **Definition of done for initial coding assignment:** M0 + M1 gates pass, including a deterministic two-Node, two-simulator E2E demo on a clean development machine.
