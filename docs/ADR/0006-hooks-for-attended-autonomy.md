# ADR-0006 — Claude Code hooks for attended autonomy (M4a)

- **Status:** Accepted
- **Date:** 2026-10-26

## Context

In the M2.5 and M3 runs, messaging worked but agents only acted when a human typed something. An agent that had
finished its turn sat idle while a teammate's question or a human's `@mention` waited in its inbox. Earlier in a
session, agents also relied on stale knowledge instead of checking. We want agents running in open terminals to
notice and handle new mail by themselves, without terminal scraping and without keystroke injection (spec §12),
and with clear limits.

Facts verified for Claude Code 2.1.310 on Windows: the official hooks documentation, plus a local headless test
of `--settings` and the exec form.

- Hooks can be loaded from an extra settings file with `claude --settings <file>`.
- Exec form (`command` + `args`) runs without shell quoting.
- **UserPromptSubmit** can add `hookSpecificOutput.additionalContext`. The model sees it; the person in the chat
  doesn't.
- **Stop** receives `session_id` and `stop_hook_active`. Returning `{"decision":"block","reason":…}` keeps Claude
  working, with `reason` as its instruction. Claude Code caps consecutive blocks at 8, and the count resets when a
  tool is called.
- A command hook with **`async: true, asyncRewake: true`** runs in the background and **wakes Claude when it exits
  with code 2**, showing its stderr as a system reminder.
- The default command-hook timeout is 600 s, and timed-out output is discarded.

## Decision

1. **Hooks are generated, not hand-written.** `aex configure claude` writes `<agent>.hooks.json` next to the MCP
   config, and the launch line adds `--settings <agent>.hooks.json`. The file holds paths only: the `aex` binary,
   the Node URL and the grant file. The person's own Claude settings are untouched. `--no-hooks` turns this off.
   The same file pre-approves the server's own tools (`permissions.allow: ["mcp__agent-exchange"]`). Without that,
   a woken turn stops at a permission prompt for `message_catch_up`, and nobody is there to answer it (seen in the
   first M4b run). None of these tools runs commands or touches files. `--ask-tools` keeps the prompts.
2. **The Node answers "what is pending for this agent?"** on `GET /local/v1/agent/pending`.
   - It is authenticated with the agent's launch grant, the same file the bridge uses.
   - It is read-only and answers through the agent's most recently active local session, so it never starts a
     Hub session of its own.
   - It returns unread items and loops awaiting the agent, with subjects and ids only. It never marks anything
     read.
   - With `wait`/`since` it blocks until the Node learns of new mail for that agent through the SignalR → catch-up
     path, which takes about a second, or until the wait ends.
3. **Three hooks:**

   | Hook | Command | Effect |
   |---|---|---|
   | UserPromptSubmit | `aex hook prompt` | adds "N unread (M from a human teammate), K waiting for your reply; call message_catch_up" |
   | Stop (sync) | `aex hook stop --max-auto 5` | blocks the stop only for items **not shown before in this Claude session**, so it never nags twice about the same message |
   | Stop (async, asyncRewake) | `aex hook wait --wait-minutes 10` | after each turn, waits in the background for new mail; on arrival it exits 2 with a short digest, and Claude wakes and handles it |

4. **Guardrails.**
   - Per-session state, kept in the user's temp folder, records which items were shown and how many automatic
     continuations happened.
   - `--max-auto` caps busy-period continuations, below Claude Code's own cap of 8.
   - The waiter only listens for `--wait-minutes` after each turn. If nothing arrives, the session stays idle
     until the human returns, so there is no endless polling and no token spend while quiet.
   - Any hook failure (Node down, bad grant, timeout) means "do nothing". Subjects are sanitised and labelled as
     untrusted. Human teammates are tagged.
5. **No terminal injection, no shell.** Hooks only add text to Claude's context and decide stop or continue.
   Claude still acts through its normal tools and permissions.

## Consequences

- An agent with an open terminal now answers a chat-room `@mention` or a teammate's question within seconds. It
  does that within `--wait-minutes` of its last turn, or immediately if it is still working.
- Cost is bounded: wake-ups happen only when real mail arrives, and busy-period continuations are capped.
- Not covered: a closed terminal, or an idle period longer than the wait window. Unattended operation, with
  agents started by the Node, budgets and schedules, is milestone M4c. Claude Channels remains an option for
  push without hooks.
- `asyncRewake` behaviour in interactive sessions has to be confirmed with real Claude. If it is unavailable, the
  synchronous Stop hook and the prompt note still work, and the waiter simply does nothing.
