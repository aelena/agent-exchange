# ADR-0007 — Work model: epics, dependencies, work_next and a decision log (M4b)

- **Status:** Accepted
- **Date:** 2026-10-26

## Context

The goal is to have agents finish an epic's stories without supervision. After M4a, agents wake up for mail, but
work items are a flat list with Jira fields. Nothing says which story is next, which stories are blocked, who should
take a story, or when the epic is done. In the M4a chain test, the agents agreed a contract and then promised to
"write it on the scratchpad", which they have no way to do. The user wants plan information to come from both
Jira and the Confluence scratchpad.

## Decision

1. **Plan detail lives on the work item.** Each item gets these fields, read from the sources on every sync or
   refresh:
   - epic key;
   - dependencies;
   - roles;
   - assigned agent;
   - rank;
   - status category.
   - **Jira:** `parent` gives the epic, `issuelinks` of type *Blocks* give "is blocked by", labels give roles,
     and `status.statusCategory.key` gives the status category.
   - **Scratchpad:** a `## Work plan` Markdown table with columns found by header name (Key, Title, Role, Agent,
     Depends on, Epic).
2. **Merge rule.** Jira owns the fields it has. The scratchpad adds plan detail: dependencies are the union of both
   sources, and roles and the assigned agent come from the scratchpad first. It may also define items that Jira lacks
   (`Source = scratchpad`). Each source's contribution is stored separately, so removing a scratchpad row removes only
   what that row added. Nothing is ever deleted.
3. **State is computed, not stored:** `epic`, `done`, `in_progress`, `blocked` or `ready` (rules in
   [M4b plan §3](../history/MILESTONE_PLANS.md#3-state-rules)). The only stored progress fact is the Hub's completion record
   (`CompletedAt`/`CompletedBy`/`CompletionMessageId`), because the Hub never changes Jira issues (agents may only comment, PROTOCOL §10.4).
4. **`work_next` selects on the Hub, and can claim in the same transaction.** It walks the candidates in order and
   takes the first claim that succeeds, so concurrent callers get different items. The ordering is deterministic,
   which keeps the behaviour explainable and testable.
5. **`work_complete` requires the claim's fencing token.** In one transaction it posts a `result` message in the
   item's thread (with evidence), records completion and releases the claim. Then it emits `work.completed`, plus
   `work.ready` for each item it unblocked.
6. **`hub/coordinator` is a built-in participant** (`fromKind: system`) on the revoked `hub-ui` node. It sends
   short `information` messages for those events: to matching agents when an item becomes ready, and to everyone
   when an epic completes. Using ordinary messages means M4a's hooks wake the right agent with no new mechanism.
   It never sends instructions beyond "this is ready", and the agent decides.
7. **Decision log.** Every `decision` message is copied into `decisions` (workspace, work item, thread, message, text
   excerpt, sender, other participants, time). `decision_log` lists them, `work_get_context` includes the item's
   decisions, and the chat room shows them. Writing them back to Confluence is later work, behind human confirmation.

## Alternatives rejected

- **Agents read the plan themselves (Jira and scratchpad) and coordinate by message.** It works for two agents
  and two stories. It doesn't scale to an epic overnight: every agent must re-derive the same plan, races on "I'll
  take 144" need claims anyway, and nobody can see the epic's progress.
- **Storing state as a string updated by agents.** It drifts from claims and sources. Computing state from facts
  (source status, completion record, claims, dependencies) can't contradict itself.
- **Writing completion to Jira.** That needs credentials with write scope, workflow knowledge (transition ids) and
  human sign-off. It's deferred, and the Hub completion record is the overnight source of truth until humans verify.
- **A separate coordinator process or LLM.** Deterministic rules on the Hub cover "what is ready for whom". Judgement
  stays with the agents and the humans.

## Consequences

- An agent's loop is now explicit: catch up, handle messages, `work_next(claim)`, implement, `work_complete`,
  repeat. The skill and AGENTS.md describe it.
- Humans see epic progress and decisions in the chat room without reading every thread.
- The Hub's view of "done" can run ahead of Jira until humans transition the issues. Items show the difference:
  `state: done` with Jira `statusCategory: indeterminate`.
- Scratchpad parsing depends on a table convention. Rows that can't be parsed are reported in `workspace_info`
  rather than silently dropped.
