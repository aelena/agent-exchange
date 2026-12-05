# ADR-0002 — Node, session identity and delegation

- **Status:** Accepted
- **Date:** 2026-10-26
- **Spec:** SPECS.md v0.2.0 §5 (sender proof), §7 (runtime registration), §9

## Context

The Hub must know *which agent session* performed every send, read, ack and claim. A request body
claiming `from: demo/claude-b` proves nothing. Two Claude terminals under the same OS account must not
end up sharing one session identity by accident. A compromised Node must not be able to act as another
Node or as an agent it was never granted. And no Hub or Node root secret may end up in `.mcp.json`, a
skill file or a prompt.

## Decision

Identity is a chain, and the Hub or the Node verifies each link:

```
Human principal → Node → RuntimeAgent → AgentSession → MCP Bridge
```

1. **Node token.** An admin enrolls a Node and lists which RuntimeAgents it may host. The Hub returns
   `aexn_<nodeId>.<secret>` once and stores only a SHA-256 hash. The token has 256 bits of entropy, so a
   slow KDF adds nothing. The Node keeps it in its private state dir. Re-enrolling rotates the token.
   The Node presents it as `Authorization: Bearer` on REST and as `access_token` on the SignalR
   negotiate/WebSocket. Every node-scoped route checks that `{nodeId}` matches the token's node.
2. **Session delegation.** For a RuntimeAgent it is enrolled to host, a Node asks the Hub to start an
   AgentSession. The Hub mints an opaque, expiring delegation token `aexd_…`, stores its hash, and
   binds it to `(sessionId, runtimeAgentId, nodeId, workspaceId)`. Agent-attributed calls carry
   `Authorization: Bearer <node token>` **and** `X-AEX-Delegation: <delegation>`. The Hub accepts a
   call only when both are valid, the session belongs to the authenticated node, and the session is
   neither ended nor expired. Request bodies never carry the sender.
3. **Launch grant.** `aex session grant --agent demo/claude-a` creates a revocable grant `aexg_…` on a
   Node. The Node stores only its hash and writes the secret to a file under `.local/` with
   owner-only permissions. A generated MCP config points to that **file path**, never to the secret.
4. **Local session token.** Whenever an MCP Bridge starts, it presents the grant to
   `POST /local/v1/sessions` on its Node. The Node starts a **fresh** Hub AgentSession and returns a
   random local token `aexl_…` that exists only in memory, in the Bridge and the Node. Every later
   Bridge call uses that token. The Hub never sees a local token. The Node never sends a grant to the
   Hub.
5. **Lifetimes.** Session presence works on a 120 s lease that bridge heartbeats refresh. Delegations
   expire 12 h after the last heartbeat at the latest. When a Node restarts, it forgets every local
   session: an old AgentSession ID is never taken as proof that a process is still running. Bridges
   must exchange their grant again, which creates a new AgentSession with the same RuntimeAgent and
   inbox.
6. **Actor for idempotency and claims** is the *RuntimeAgent*. A retry from a restarted session still
   deduplicates, and an agent can release its own claim after a crash if it presents the fencing token.
   **Attribution** (audit, `senderSessionId`) is the *AgentSession*.

## Alternatives rejected

- **One shared developer token in `.mcp.json`.** Not revocable per session, leaks into config, and
  lets one session impersonate another.
- **Node signs JWTs for sessions.** Adds key management and still needs server-side revocation. Opaque
  tokens with server lookup are simpler at this scale.
- **Bridge connects to the Hub directly.** Breaks the Node trust boundary and would put Hub credentials
  on every agent process.

## Consequences

- An attacker needs the node token *and* a live delegation to act as an agent, and even then only as
  agents enrolled for that Node.
- Local isolation between two Nodes running as the same OS user proves protocol identity, not hostile
  process isolation: both state dirs are readable by that user. This is documented in `SECURITY.md`.
  Real isolation needs separate OS users, containers or machines, which M3 covers.
- Reopening Claude always creates a new session. Inbox history belongs to the RuntimeAgent, so nothing
  is lost.
