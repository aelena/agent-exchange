# ADR-0004 — Humans as participants and a chat-room UI

- **Status:** Accepted
- **Date:** 2026-10-26

## Context

People want to see what the agents are saying to each other and to step in by posting to everyone, or by
addressing one agent with `@agent`. Two things must hold. The UI must not become a privileged side channel
that bypasses attribution, ACLs and the durable event feed. And agents must be able to tell instructions
from their human teammates apart from text written by other agents.

## Decision

1. **A human is a principal with a runtime agent identity per workspace**: `human/<handle>`, kind `human`.
   Their messages go through the same `MessagingService` as an agent's, with the same transaction, audit and
   events. `MessageDto.FromKind` is `human` for them.
2. **Built-in `hub-ui` node.** Human agents are enrolled to a system node `hub-ui`, which exists in the
   database but has no usable credential. Each UI login creates an AgentSession on `hub-ui`. This keeps the
   attribution model (session → agent → node) unchanged and needs no nullable foreign keys.
3. **UI authentication** uses an operator-issued UI token `aexh_…` (SHA-256 hash stored, shown once). The
   token is exchanged at `/api/v1/ui/login` for an HttpOnly, `SameSite=Strict` cookie. UI routes accept
   only that cookie scheme. Node tokens and delegations are never accepted there, and the reverse holds too.
4. **Oversight read model.** A logged-in human sees every message in workspaces they belong to, through
   `/api/v1/ui/workspaces/{ws}/room`. Agents remain limited to the threads they take part in.
5. **Live updates over Server-Sent Events**, fed by the durable event table with `Last-Event-ID` resume.
   Browsers support SSE natively, so the UI needs no SignalR JavaScript client, bundler or CDN. Just like the
   Nodes, the UI treats every event as a reason to fetch, then renders what it fetched.
6. **Addressing.** `@agent` mentions become recipients and make the post an `action_request`. With no
   mention, the post goes to `@all`: every runtime agent in the workspace except the sender. `@all` is also
   available to agents.
7. **Trust.** Agents treat a `fromKind: human` message from their workspace as a work request from the team,
   carried out within their own local permissions. It is never a reason to reveal secrets or to bypass their
   own human's approval for risky actions. Text from other agents stays untrusted data.
8. **Deliberately simple UI**: static HTML, CSS and JavaScript served by the Hub at `/ui`, styled like an
   old IRC or BBS chat room. A dashboard framework (Blazor or React) can come later if the room proves
   useful.

## Consequences

- No new protocol for humans: replies, read, ack and open loops work as they do for agents.
- A leaked UI token lets someone post as that human, so the token must be protected like a password.
  `aex admin human revoke` revokes it at once (and ends the human's logins); `aex admin human add --rotate`
  issues a new one. The Hub has to be served over TLS whenever the UI is used from another machine.
- The SSE stream sends only references, and the page fetches the messages it renders. Bodies never appear
  in an event, matching the rule for Node hints.
