# ADR-0008: Supervision levels, review and scratchpad writes (M4b.2)

- **Status:** Accepted
- **Date:** 2026-10-27

## Context

The real-Claude epic run of 2026-10-27 ([REAL-CLAUDE-RUNS §3](../history/REAL-CLAUDE-RUNS.md)) finished DEMO-140 in 29
minutes. It also showed three gaps:

1. **The agents asked the human, over and over, to copy a decision to the scratchpad.** They couldn't write it
   themselves, and the DEMO-142 acceptance criteria required it.
2. **An agent stopped with ready work in front of it and waited 17 minutes for "the word".**
3. **Nothing tells agents how much to decide on their own.** During the day a person wants to be asked. Overnight
   the same person wants the agents to decide, leave a trail, and keep going.

The user asked for one switch in the chat room that moves the team between "check with us first" and "decide
yourselves". It must work in real time, and Jira stories must be able to set it per item. The user also decided
that agents may write to the scratchpad, "with those limits and never overwriting human" edits. Moving issues to
Done in Jira stays a human step.

## Decision

1. **Two supervision levels: `supervised` and `autonomous`.**
   - Each workspace has a level. It starts from the Hub settings (`Workspaces:{slug}:Supervision`, default
     `supervised`).
   - Any human member can change it from the chat room. The change is logged, and `hub/coordinator` tells every
     agent at once.
   - A work item can set its own level:
     - Jira: a label `aex-supervised` or `aex-autonomous`;
     - scratchpad: a `Supervision` column in the `## Work plan` table.
2. **The stricter setting wins.**
   - An item's effective level is the strictest of the workspace level and the item's own Jira and scratchpad
     settings.
   - Switching the room to `supervised` therefore tightens everything at once.
   - An `aex-supervised` story stays supervised through an autonomous night. A label can never loosen a
     supervised room.
3. **The Hub enforces the level wherever the Hub is the one acting.**
   - **`work_complete`.**
     - `autonomous`: the item becomes `done`.
     - `supervised`: the item becomes **`review`**.
       - The claim is released and the result message is posted, as before.
       - Approving it makes the item `done`, and the coordinator then announces what it unblocked.
       - Rejecting it returns the item to the agent that completed it, with the reviewer's note.
       - Items that depend on an item in `review` stay blocked.
   - **Scratchpad writes.**
     - `autonomous`: the Hub applies the change straight away.
     - `supervised`: the change waits in the chat room for a human to approve or reject it.
4. **Agents always know the current level.**
   - `work_next`, `work_get_context`, `work_list` and `message_catch_up` return the effective level.
   - The bridge's guidance says what each level means for decisions only an agent can make:
     - `supervised`: ask a human about open questions and approvals in the chat room.
     - `autonomous`: decide, record a `decision` that says it was decided without a human, and continue.
   - These parts are guidance, not enforcement. An agent's own choices can't be enforced from the Hub.
5. **Agents may change the scratchpad only through limited operations, never by editing the page freely:**
   - `add_decision`: append a dated line to the **Decisions** section, naming the work item, the agent and the
     decision message;
   - `resolve_question`: tick one open question (`- [ ]` to `- [x]`) and add a reference to the decision that settled it;
   - `add_note`: append a line to an **Agent notes** section, created at the end of the page if it is missing.
6. **A scratchpad write never overwrites a human edit.**
   - Each operation only inserts lines or ticks one checkbox. It never deletes or rewrites existing text.
   - Each write is applied to the page as it is at that moment, and saved only if the page hasn't changed in
     between: the version number for Confluence, the content hash for the fake. If the page changed, the Hub
     re-reads it and applies the operation again.
   - If the target line is gone or was edited (for example, the question was reworded), the write fails with
     `scratchpad_conflict` and nothing is written.
   - Confluence needs a token with write access, kept in the Hub's settings like the read token. Jira stays
     read-only.
7. **Agents that join an epic are nudged to keep working.**
   - Calling `work_next` with an `epic` records the agent as working that epic.
   - The pending summary the hooks read now also lists **ready work**: items ready for the agent in an epic it is
     working, while it holds no claim.
   - The Stop hook blocks a stop once per ready item, with "INFO, not an error: DEMO-144 is ready for you. Continue
     with work_next". This counts towards the existing limit on automatic continuations.
8. **One decision per agreement.** When proposals cross, the agent whose role owns the work item records the
   `decision`. Otherwise, whoever accepts records it. This is guidance only. The decision log keeps whatever is sent.

## Consequences

- An overnight run becomes "set the room to autonomous, leave". Stories that need a person carry `aex-supervised`
  and wait in `review` or in the approvals list until morning, while unrelated work continues.
- Reversed: "the Hub never writes the scratchpad" (ADR-0005, ADR-0007). It now does, only through the operations
  in point 5. The Hub still never changes Jira issues. Since 2026-10-30 agents may comment on them (`jira_comment`,
  PROTOCOL §10.4), by the user's decision; transitions stay with humans.
- New state `review`; `work_list` and the board show it. Epic progress counts it as not done.
- New stored facts: the workspace level and when it changed, per-item review records, pending and applied
  scratchpad changes, and epic membership.
- Not in this ADR: stopping or pausing agents, budgets, and runs without an open terminal (M4c).
