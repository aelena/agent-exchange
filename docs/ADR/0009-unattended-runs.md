# ADR-0009: Unattended runs (M4c)

- **Status:** Accepted
- **Date:** 2026-10-27

## Context

The goal since M4a is a team of agents that works through an epic overnight. M4a gave agents in open terminals a
way to notice mail (hooks). M4b gave them a work model (`work_next`, `work_complete`, the coordinator). M4b.2 gave
them a supervision level, so a room set to `autonomous` lets them decide and keep going. The two real-Claude epic
runs ([REAL-CLAUDE-RUNS §3, §4](../history/REAL-CLAUDE-RUNS.md)) finished DEMO-140, but only with a person nearby:

1. **Someone opened two terminals and typed the first message.** Nothing starts an agent, or restarts one that
   exited, crashed or hit a limit.
2. **An idle session stays idle.** The `asyncRewake` waiter listens for `--wait-minutes` (10 by default) after each
   turn. A teammate's answer that arrives an hour later wakes nobody.
3. **Nothing limits spend or time**, and nothing ends the night when the epic is done.
4. **A claim can wait on a human for hours.** In §7, A held its DEMO-145 claim for 25 minutes while it waited for
   an approval, against a one-hour lease. Overnight, the lease would run out or the item would sit claimed and
   unworked.
5. **The agents ran in the user's sandboxes in auto permission mode.** That is fine for a demo, but not for a real
   repository with nobody watching.

Facts verified for Claude Code 2.1.311 (`claude --help`):

- `-p/--print` runs one non-interactive turn and exits. `--output-format stream-json` reports each step and a final
  result with the cost.
- `--max-budget-usd <amount>` caps the API spend of one `--print` run.
- `--session-id <uuid>` fixes the session id, and `--resume <id>` continues a session, so a runner can resume the
  same conversation turn after turn.
- `--mcp-config`, `--strict-mcp-config`, `--settings` (hooks), `--permission-mode` and `--append-system-prompt`
  work with `--print`, as the attended launch already uses them.

Verified by the M4c spike (2026-10-28, Claude Code 2.1.311 on Windows 11, subscription login, `--model haiku`):

- **Stop hooks block in `--print` mode.** A Stop hook from `--settings` that returned
  `{"decision":"block","reason":…}` made the turn continue with the reason as its next instruction. The hook ran a
  second time with `stop_hook_active: true`, and the turn ended. The result reported `num_turns: 2`.
  `--include-hook-events` puts every hook start and response into the stream.
- **Session ids.** The first turn takes `--session-id <uuid>`. Later turns take `--resume <uuid>` alone and keep the
  same id; the agent remembered a word from turn 1. `--session-id` together with `--resume` is refused unless
  `--fork-session` is also given. Reusing `--session-id` for an existing session fails with "Session ID … is already in use".
- **The subscription limit is reported before it is reached.** Every turn's stream contains a `rate_limit_event`.
  Its `rate_limit_info` holds a `status` of `allowed`, `allowed_warning` or `rejected`, plus `resetsAt` in Unix seconds and
  `rateLimitType` (`five_hour`, `seven_day`, …). It also holds `unifiedWindows`, with `utilization` (0..1) and
  `resetsAt` for each window. A real `rejected` was not provoked, because that would spend the user's quota; the values
  come from the CLI's own schema. The runner reads this event after every turn. On `rejected` it stops the run cleanly
  as `limit_reached`, with the reset time in the report, and does not retry. It may also stop early on
  `allowed_warning` or on a configured utilization threshold.
- **`--max-budget-usd` stops with a result, not a crash.** The process exits with code 1, and the stream's final
  `result` has `subtype: "error_max_budget_usd"`, `is_error: true` and `errors: ["Reached maximum budget ($…)"]`.
- **Windows can kill a turn's whole tree.** A turn running `ping -n 120` through the Bash tool had this tree:
  `claude.exe` → `bash.exe` → `bash.exe` → `PING.EXE`, with conhosts alongside. `taskkill /PID <claude> /T /F` ended
  every process in it; the runner uses `Process.Kill(entireProcessTree: true)`. The session resumed cleanly after
  the kill, and the agent knew its last command had been interrupted.
- **Launching details for the runner.**
  - The `claude` on PATH can be an npm shim (`claude.ps1`/`claude.cmd`). The runner resolves the native
    `…/@anthropic-ai/claude-code/bin/claude.exe` or makes the path configurable.
  - Stdin is redirected or closed. Without that, `-p` waits 3 s for piped input and warns.
  - `--setting-sources project` keeps the user's own hooks (such as SessionStart notes) out of a run. `--settings`
    hooks still apply, and subscription login is unaffected.

## Decision

The user chose points 1, 4, 5 and 8 on 2026-10-27: only the PC starts a run, budgets count hours and turns
(subscription login), a human wait parks the item, and each run works in its own worktree and branch.

1. **The Node runs the agents: `aex agent run`.**
   - `aex agent run --agent demo/claude-b --epic DEMO-140 [--until 06:00] [--max-turns …]` starts a runner for
     one agent on this Node. One runner per agent, so two agents on one PC are two runners.
   - The runner starts Claude headless (`claude -p --output-format stream-json`), with the same MCP config, hooks
     and grant that `aex configure claude` writes today, and an opening prompt: "you are on an unattended shift
     for DEMO-140; catch up, then loop `work_next` / `work_complete`".
   - When the turn ends, the runner decides what happens next (point 3). It continues **the same Claude session**
     with `--resume`, so the agent keeps its memory of the night.
   - Starting a run is a local act on the PC that does the work: the Hub and the chat room can stop a run, but
     cannot start one (point 6).
2. **Waiting costs nothing.** Between turns, the runner long-polls the Node's existing
   `GET /local/v1/agent/pending?wait=…` (ADR-0006), now including ready work (ADR-0008). No Claude process runs
   while there is nothing to do. This replaces the 10-minute `asyncRewake` window for unattended agents: an answer
   at 03:00 wakes the agent at 03:00.
3. **After each turn the runner checks, in order:**
   1. **Stop:** the epic is complete; the window has ended; the budget is used up; a human pressed Stop; or the
      agent failed N times in a row (crash loop). The runner posts why it stopped (point 7) and exits.
   2. **Work or mail waiting:** resume at once with a short prompt naming what is waiting ("DEMO-144 is ready for
      you", "1 reply from demo/claude-a").
   3. **Nothing:** wait (point 2). With a per-agent cap on turns per hour, so that a mail loop between two agents
      can't spend the budget.
4. **Budgets are per run, in hours and turns, enforced by the runner.** The agents run on a subscription login
   (user, 2026-10-27), so there is no per-call bill to cap. A run has a window (`--until`, or `--hours`), a maximum
   number of turns, and a maximum of turns per hour. Whatever runs out first ends the run. The cost each turn
   reports is added up and shown in the report for information only. `--max-budget-usd` stays available as an
   option, for a teammate who runs on an API key.
5. **Waiting on a human releases the claim: `work_park`.**
   - New tool `work_park(claim, reason, waiting_on)`: the agent says it can't go on until a human answers (an
     approval only a named person can give, a question the room is supervised for).
   - The Hub releases the claim and puts the item in a new state, **`waiting`**, still assigned to that agent. It
     isn't offered to anyone else, and it shows on the board as "waiting for Ana: copy approval".
   - When a human answers in that thread, or approves on the board, the item becomes `ready` for the same agent
     and the coordinator tells it. The runner then wakes the agent (point 2).
   - Meanwhile the agent takes other ready work. A night isn't lost on one question.
6. **The chat room shows runs and has a Stop button.**
   - The runner registers with the Hub through its Node: agent, epic, window, budget, started by. The board shows
     "claude-b on DEMO-140 until 06:00, 14 of 60 turns" for each run.
   - Any human member can press Stop. The Node ends the run after the current turn (or kills it after a grace
     period). Stopping is always safe, so the chat room can do it. Starting means running code on someone's PC,
     so only that PC can do it.
7. **The night leaves a report.** When a run stops, the runner posts a summary to the chat room: items done, in
   review, waiting (and on whom), decisions recorded, turns, cost, and why it stopped. Each turn's stream-json goes
   to `.local/runs/<run-id>/` on the Node, for the human who wants the detail.
8. **Isolation: each run works in its own git worktree on its own branch** (`aex/<agent>/<run-id>`), created from
   the base branch the human names. The agent commits there. It never pushes to the base branch, and merging stays
   a human step in the morning, just as moving Jira to Done does. Permission mode stays the human's choice
   (`--permission-mode`, default `auto`), with a deny list for pushes and force operations.

## Options considered

- **Keep interactive terminals and lengthen the hook wait.** No new parts, but a closed laptop lid, a crashed
  session or a permission prompt ends the night, and every idle hour holds a 600 s hook timeout in a loop.
- **A Hub-side scheduler that starts agents.** One place to see and schedule runs, but the Hub would need a way to
  start processes on members' PCs. That is a remote-execution channel the design has avoided since ADR-0001.
- **Claude Agent SDK instead of the CLI.** More control over the loop, but a second way to configure tools and
  hooks next to the one the attended setup uses. The CLI's `--print --resume` is enough for one turn at a time.
- **Keep the claim while waiting on a human, with the Hub extending the lease.** Simpler, but the item looks
  "in progress" all night, and nothing else on it can move.

## Consequences

- An overnight run becomes: set the room to `autonomous`, run `aex agent run … --until 06:00` for each agent, and leave.
  In the morning: read the report, approve what is in review, answer what is waiting, merge the branches.
- New parts: the runner in `aex`, the `waiting` state and `work_park` (22 tools), run records and Stop on the Hub,
  a runs panel on the board.
- Usage is bounded per run (hours and turns), and idle time is free.
- Not in this ADR: runs across several PCs coordinated by schedule (each PC starts its own), and pausing a run.
