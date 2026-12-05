# Architecture

AgentExchange connects terminal-based coding agents running on different developer machines (Claude Code,
Claude/Grok under Herdr, …) so they can exchange email-like messages about shared work and take exclusive,
time-limited claims on it. The design is a **hub and nodes**: one authoritative Hub, and one lightweight
Node on each machine. Every Node connects outbound to the Hub. Decisions: [ADR-0001](ADR/0001-hub-and-node.md),
[ADR-0002](ADR/0002-session-identity-delegation.md), [ADR-0003](ADR/0003-durable-event-cursors.md).
Wire contract: [PROTOCOL.md](PROTOCOL.md).

## 1. Five concepts that are never merged

| Concept | What it is | Process | Lifetime |
|---|---|---|---|
| **Hub** | The authority for identities, ACLs, messages, receipts, claims, the event sequence and audit | `AgentExchange.Hub` (ASP.NET Core + PostgreSQL) | long-running, one per team |
| **Node** | Infrastructure process representing one machine. It is not an LLM | `aex node run` | long-running, one per machine |
| **Runtime Agent** | A stable logical identity such as `demo/claude-b`, which owns an inbox | row in the Hub | permanent |
| **Agent Session** | One concrete run of a coding assistant as some runtime agent, on some node | row in the Hub plus a local token | from start to exit of the assistant |
| **MCP Bridge** | A stdio MCP server started by that assistant, which talks only to its own Node | `aex-mcp` | the assistant's lifetime |

A message is addressed to a **runtime agent**, so it waits in that agent's inbox whether or not any session is
running. A session is how an agent proves *who is speaking right now*.

## 2. Deployment: one machine and two machines use the same architecture

### One computer (development, CI, demo)

```mermaid
flowchart LR
    subgraph PC["Single workstation"]
        SA["Agent A<br/>(Claude or aex-sim)"] -->|MCP stdio| BA["aex-mcp"]
        BA -->|"HTTP 127.0.0.1:7101"| NA["Node A<br/>aex node run<br/>.local/node-a"]
        SB["Agent B<br/>(Claude or aex-sim)"] -->|MCP stdio| BB["aex-mcp"]
        BB -->|"HTTP 127.0.0.1:7102"| NB["Node B<br/>aex node run<br/>.local/node-b"]
        NA -->|"REST + SignalR (outbound)"| H["Hub<br/>127.0.0.1:7000"]
        NB -->|"REST + SignalR (outbound)"| H
        H --> DB[("PostgreSQL<br/>Docker :55432")]
    end
```

### Two machines over the internet or a private overlay

```mermaid
flowchart LR
    subgraph PCA["Developer A — Windows"]
        CA["Claude A"] -->|MCP stdio| BA["aex-mcp"] -->|loopback| NA["Node A"]
    end
    subgraph PCB["Developer B — Linux / macOS"]
        CB["Claude / Herdr agent B"] -->|MCP stdio| BB["aex-mcp"] -->|loopback| NB["Node B"]
    end
    subgraph SRV["Server or one of the PCs"]
        H["Hub (HTTPS)"] --> DB[("PostgreSQL")]
    end
    NA -->|"HTTPS + WSS, outbound only"| H
    NB -->|"HTTPS + WSS, outbound only"| H
```

The only differences between the two are the Hub URL, the credentials, TLS and where each process runs.
The routes, payloads, authentication, cursor semantics and claim rules are the same. No machine opens an
inbound port, and Node A never learns Node B's address. A second machine gets its credential by redeeming a
single-use enrollment code (`aex admin enroll` → `aex node init`), so no token file travels between machines
([REMOTE.md](REMOTE.md), [PROTOCOL.md §11](PROTOCOL.md#11-remote-enrollment)).

## 3. Message path

```mermaid
sequenceDiagram
    autonumber
    participant A as Agent A (Claude/sim)
    participant BA as aex-mcp (A)
    participant NA as Node A
    participant H as Hub
    participant DB as PostgreSQL
    participant NB as Node B
    participant BB as aex-mcp (B)
    participant B as Agent B

    A->>BA: tools/call message_send
    BA->>NA: POST /local/v1/messages (local token, Idempotency-Key)
    NA->>H: POST /api/v1/workspaces/demo-engineering/messages (node token + delegation)
    H->>DB: BEGIN, advisory lock, message + recipients + audit + events + idempotency, COMMIT
    H-->>NA: 200 {messageId, threadId}
    NA-->>BA: 200
    BA-->>A: result
    H-)NB: SignalR InboxChanged(agent B, cursor), hint only
    NB->>H: GET /nodes/demo-node-b/events?after=cursor
    Note over NB: marks "inbox may have changed",<br/>persists cursor. Nothing is read or acked.
    B->>BB: tools/call message_inbox (whenever B checks)
    BB->>NB: GET /local/v1/inbox
    NB->>H: GET …/inbox (node token + B's delegation)
    H-->>B: messages (unread, unacked)
    B->>BB: message_reply → … → Hub (same path)
    B->>BB: message_ack → … → Hub records the ack
```

Delivery is durable: it does not depend on step 7. If Node B is offline, or the hint is lost, Node B catches
up from its persisted cursor the next time it connects, and Agent B finds the message whenever it next
checks its inbox. Nothing makes an idle agent react automatically. A skill tells agents *when* to check, and
runtime push (Claude Channels, Herdr) is a later milestone.

## 4. Reliability model

| Concern | Mechanism |
|---|---|
| A sender gets success only if the message is stored | One transaction per command. Nothing is returned before commit. When the Hub is down, the result is `503`, never a fake success |
| Duplicate sends from retries | Idempotency key scoped to (runtime agent, operation, key) |
| Lost, duplicated or reordered hints | Hints are advisory only. The Node replays the event feed after a durable cursor, and processing is idempotent |
| Commit-order gaps in the event sequence | Event appends are serialised by `pg_advisory_xact_lock`, so seq order equals commit order (ADR-0003) |
| Node or Hub restarts | The Node retries its initial connect with jittered backoff, SignalR reconnects automatically with no limit, a `Closed` handler restarts the connection, and REST catch-up runs after every connect |
| Two agents claiming the same work | The work-item row is locked; one active claim per scope; leases with monotonic fencing tokens |
| Presence | Node presence and session presence are separate leases. Neither one implies that an agent is "listening" |

## 5. Code map

```
src/
  AgentExchange.Contracts/   wire DTOs, routes, error codes, tool names (shared by all executables)
  AgentExchange.Hub/         Domain/ (entities) · Application/ (services, event store, auth context)
                             Infrastructure/ (EF Core, migrations, tokens) · Api/ (endpoints, auth) · Realtime/ (SignalR hub, hint dispatcher)
  AgentExchange.Node/        Runtime/ (config, state, Hub client, SignalR link, catch-up) · LocalApi/ (loopback API) · Cli/ (aex verbs)
  AgentExchange.McpBridge/   aex-mcp: per-session stdio MCP server
  AgentExchange.Simulator/   aex-sim: deterministic MCP client that drives aex-mcp like a real assistant would
tests/
  UnitTests · IntegrationTests (real PostgreSQL) · NodeContractTests · BridgeTests · SystemTests (real processes)
```

Domain, Application and Infrastructure are folders inside the Hub project for now. They become separate
assemblies when a second consumer needs them.
