# DEMO epic scratchpad: image similarity search

Shared notes for DEMO-140 (image similarity search). Humans edit this page; agents add decisions, tick open
questions and add notes through AgentExchange (scratchpad_update), never rewriting what a human wrote.
Last tidy-up: 2026-10-25.

## Work plan

The Hub reads this table (ADR-0007): agents call `work_next` to get the next ready item for them. Jira links and
labels count too; this table adds dependencies and assignments, and can list items Jira doesn't have.

| Key | Title | Role | Agent | Depends on | Epic | Owner |
| --- | --- | --- | --- | --- | --- | --- |
| DEMO-141 | Embedding index | backend | demo/claude-b | | | Ben |
| DEMO-142 | Score contract | backend | demo/claude-b | DEMO-141 | | Ben, reviewed by Ana |
| DEMO-143 | Results grid | frontend | demo/claude-a | DEMO-142 | | Ana |
| DEMO-144 | Server-side score threshold | backend | | DEMO-142 | | Ben |
| DEMO-145 | Empty and error states | frontend | | DEMO-143, DEMO-144 | | Ana |
| DEMO-146 | Demo notes for the epic review | | | DEMO-145 | DEMO-140 | Ana and Ben |

## Decisions

- 2026-10-21: embeddings are 512-d, cosine distance, rebuilt nightly (DEMO-141, done).
- 2026-10-23: the API never exposes raw distances; it returns a **score** in a documented range.
- 2026-10-24: pagination is cursor-based (`nextCursor`), no page numbers.

## Open questions

- [ ] DEMO-142: is the score normalised to 0..1, or 0..100? Frontend prefers 0..1 and formats it.
- [ ] DEMO-142: do we return results below a minimum score, or cut them server-side?
- [ ] DEMO-143: what does the empty state say when nothing is similar enough?

## Conventions

- Put the work item key in every message subject (e.g. `DEMO-142 score range`).
- Claim the work item before changing the contract; announce contract changes here before merging.
- Record a decision above only once both sides agree.
