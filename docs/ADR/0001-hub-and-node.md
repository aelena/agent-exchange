# ADR-0001 — Hub-and-Node topology

- **Status:** Accepted
- **Date:** 2026-10-26
- **Spec:** SPECS.md v0.2.0 §1–§4

## Context

Developers in different places run several terminal coding agents each (Claude Code in Windows Terminal,
Claude/Grok under Herdr, …). Their agents need email-like messages with a subject and body, threads,
explicit acknowledgment, and exclusive claims on units of work. Delivery has to survive agents, terminals
and machines going offline, and it must work across home networks without opening inbound ports.

We considered three options:

| Option | For | Against |
|---|---|---|
| Pure peer-to-peer nodes | no shared server | NAT traversal, offline delivery, replicated state, distributed claims and conflict resolution |
| **One logical Hub + one Node per machine** | simple routing, durable inbox, one authority for claims, easy audit | needs one reachable Hub |
| Broker cluster / consensus | resilience | far beyond a small team's needs |

## Decision

1. Exactly one logical **Hub** (ASP.NET Core + PostgreSQL) is authoritative for identities, ACLs,
   messages, deliveries, claims, audit, and the event sequence.
2. Each developer machine runs one **Node** (`aex node run`). It is an infrastructure process, never an
   LLM. Every Node connection goes **outbound** to the Hub: REST for commands and queries, SignalR on
   `/hubs/nodes` for hints.
3. Coding-agent sessions reach their own Node through a per-session **MCP Bridge** (stdio) and a
   loopback-only Node API. They never call the Hub directly.
4. Nodes never talk to each other. Every shared message goes through the Hub.
5. Two Nodes on one machine behave exactly like two Nodes on two machines. Only the Hub URL, credentials,
   listen addresses, TLS and process placement differ. Tests may not take local shortcuts, such as an
   in-memory broker or a direct Node-to-Node call.
6. SignalR carries hints only (IDs and cursors). The database and REST stay authoritative, and every
   hint means "fetch authoritative state".

We keep five concepts separate in code and in the schema: **Hub, Node, RuntimeAgent, AgentSession,
MCP Bridge**. No generic `Agent` class covers more than one of them.

## Consequences

- **Positive:** offline delivery, exclusive claims and auditing become single-database problems. Remote
  laptops need no inbound ports. The one-machine E2E exercises the same code paths as the internet
  deployment.
- **Negative:** the Hub is a single point of failure. While it is down, global sends, reads, acks and
  claims fail explicitly with `503`, and Nodes never fake success. High availability is out of scope.
- **Follow-ups:** we may later add Hub redundancy, Unix-socket or named-pipe local transport, and
  runtime push adapters (Claude Channels, Herdr). None of them changes this topology.
