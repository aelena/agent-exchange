# ADR-0003 — Durable event ordering, cursor checkpoint and replay

- **Status:** Accepted
- **Date:** 2026-10-26
- **Spec:** SPECS.md v0.2.0 §6 (SignalR), §10 (reliability), risk 3

## Context

Nodes learn that something changed via SignalR hints, but SignalR is ephemeral: hints get lost during
disconnects, duplicated after reconnects, and reordered. Nodes therefore replay a durable, ordered
event feed over REST, starting strictly after their last applied cursor.

The classic trap: transaction T1 takes sequence value 41, T2 takes 42, and T2 commits first. A reader
then sees 42, advances its cursor to 42, and never sees 41 when T1 commits. A plain `bigserial`
column is not enough.

## Decision

1. **Single gap-free append order.** Every transaction that appends events first runs
   `pg_advisory_xact_lock(<event-append-key>)` and then calls `nextval` on the event sequence. The lock
   is held until commit or rollback, so sequence order equals commit order. A rolled-back transaction
   burns its numbers before anyone later can take a higher one, so a gap in the numbering never hides
   an event that becomes visible later. Readers can therefore safely treat "highest visible seq" as a
   frontier.
   *Cost:* event-producing writes are serialised for the few milliseconds the commit takes. That is
   acceptable for a small-team coordination hub, and the event table stays the only ordering authority.
2. **The event table is the outbox.** `events(seq, workspace_id, type, target_agent_id,
   work_item_key, ref_id, created_at)` holds IDs and references only, never message bodies. The rows
   commit in the same transaction as the domain rows they describe.
3. **Audience.** A Node may read an event when its target agent is enrolled to that Node. For
   workspace-wide claim events, the Node must host any agent in that workspace. The Hub applies this
   filter on every page.
4. **Paging.** `GET /nodes/{id}/events?after=c&limit=n` reads, in one snapshot, the next `n` committed
   events of *any* audience with `seq > c`. It returns the ones visible to the Node in ascending order,
   with `nextCursor` = the last *scanned* seq, even if no event in between was meant for this Node, and
   `hasMore` when the window was full. An empty window returns `nextCursor = c`. So cursors advance past
   foreign events without unbounded scans. Because of rule 1, every seq at or below the last scanned one
   is either visible or will never exist.
5. **Node checkpoint.** The Node processes a page by marking per-agent "inbox may have changed" and
   updating its claim-hint cache. It then writes `cursor.json` atomically (temp file plus rename) and
   only then advances its in-memory cursor. If it crashes in between, the page is simply replayed.
   Processing is idempotent.
6. **Hint dispatch.** The Hub's `EventDispatcher` tails the event table from the frontier it saw at
   startup. A wake-up signal from the write path triggers it, and a 1 s poll backs that up. For each
   event it sends `InboxChanged{agentId, cursor}` or `ClaimChanged{workItemKey, cursor}` to the
   server-assigned group `node:{nodeId}` of each Node in the audience. Delivery is at least once and
   best effort. If the Hub restarts, it does not resend old hints: Nodes catch up by REST on reconnect
   anyway.
7. **When Nodes catch up:** on every initial connect and every reconnect, at startup, and on any hint
   (coalesced, so one catch-up is in flight at a time and at most one queued behind it). Hints carry
   no data that is trusted.

## Verification

- An IntegrationTest commits concurrent event writers with random delays inside their transactions.
  A reader polls continuously and checks that every observed prefix has no gaps and that it never
  skips a seq that later appears.
- A SystemTest drops and duplicates hints (Hub restart, forced SignalR reconnect) and checks that each
  logical message is processed exactly once and the final cursor equals the frontier.

## Alternatives rejected

- **Commit-timestamp ordering or `xmin` tricks:** these depend on Postgres internals and are easy to get
  subtly wrong.
- **A separate outbox dispatcher that assigns its own dispatch sequence:** a valid design, but it adds
  a second ordering and a moving part. We can switch to it if append throughput ever matters.
- **SignalR stateful reconnect as the queue:** the spec rules it out, because it is an in-memory
  buffer, not a system of record.
