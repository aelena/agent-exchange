# ADR-0010: Coding agents other than Claude Code (Codex, Grok)

- **Status:** Accepted (first step); hooks and remote access open
- **Date:** 2026-10-30

## Context

Everything so far was built and verified with Claude Code. The collaborator also uses "GrokBot" and ChatGPT for
coding, and the user asked to account for them. An agent reaches AgentExchange through `aex-mcp`, a local **stdio**
MCP server that talks to the Node on the same machine. Claude Code adds hooks on top: a start-of-session digest, a
Stop hook that keeps a busy agent working and reports token usage, and an `asyncRewake` waiter that wakes an idle one.

Research of 2026-10-30 (official docs where available; third-party sources marked):

| Client | Local stdio MCP | Config | Hooks | Token usage | AGENTS.md |
|---|---|---|---|---|---|
| **OpenAI Codex** (CLI, IDE extension, Codex in the ChatGPT desktop app; one shared config) | yes | `~/.codex/config.toml`, or `.codex/config.toml` in a trusted project: `[mcp_servers.<name>]` | yes: SessionStart (stdout and `additionalContext` injected), Stop with `decision: "block"` (continues with the reason as a prompt), `async` hooks delivered at the next safe point; in `hooks.json` or `[hooks]` | yes: `turn.completed` in `codex exec --json`; `token_count` events in `~/.codex/sessions/**.jsonl` | yes, natively |
| **xAI Grok Build** (`grok` CLI, open source) | yes | `~/.grok/config.toml`, or `.grok/config.toml` in a trusted project; also reads `.mcp.json` | yes, Claude-like event names; only PreToolUse can block, passive hooks' stdout is ignored, no context injection or rewake documented | unconfirmed (stream schema unpublished; `~/.grok/sessions/**/chat_history.jsonl`) | likely (third-party sources) |
| **xAI Grok Bot** (cloud agents with their own computer; Mac and iPhone apps are clients) | stdio runs on xAI's cloud computer, so the laptop's Node is unreachable | added in chat, by URL or command | no | no | no |
| **ChatGPT chat** (desktop and web, developer mode / connectors) | no: remote HTTPS MCP only (SSE or streamable HTTP, OAuth or none) | in the app | no | no | no |

## Decision

1. **Codex and Grok Build use `aex-mcp` unchanged.** `aex configure codex` and `aex configure grok` create a launch
   grant and write the `[mcp_servers.agent-exchange]` table into the project's `.codex/config.toml` or
   `.grok/config.toml`, between marker comments, so a re-run replaces only that block and keeps the user's settings.
   The team scripts gain `codex` and `grok` commands next to `claude`: open the tunnel, start the Node, write the
   config, copy `AGENTS.md` into the folder when it is missing, and start the client with the start-of-shift prompt.
2. **No hooks for them yet.** They are documented, but not verified here, and Grok Build's passive hooks cannot inject
   context. Until ported, these agents are not woken by new mail and their tokens are not tracked; `AGENTS.md` tells
   them to call `message_catch_up` when they start a task and before they finish. The usage route already accepts
   `client: codex` and `grok`, and prices can be configured under `Usage:Prices`.
3. **Grok Bot and the ChatGPT chat app are out of scope for now.** They would need a remote MCP endpoint reachable
   from the internet (a Hub-hosted MCP with per-agent credentials, or a tunnel to a Node), which is a security design
   of its own. Revisit if the collaborator actually works there rather than in Codex or Grok Build.

## Consequences

- Teammates on Codex or Grok Build get messaging, claims, work planning, context, scratchpad writes and Jira comments,
  with the same identity model (one runtime agent per terminal, a grant per agent).
- They behave like Claude Code before M4a: they see new mail when they look. Pairing them with Claude agents works,
  but an idle Codex or Grok agent will not answer until a human prompts it.
- Next steps, once the collaborator confirms which client he uses:
  - **Codex:** port SessionStart (digest), Stop (keep working, report usage from the session JSONL) and an `async`
    mail waiter to `.codex/hooks.json`; verify on a real session.
  - **Grok Build:** check whether a Stop hook can at least report usage; wake-on-mail likely needs a resumed `grok -p` run.
  - Verify on a Mac: the `configure` output, the trust prompt, and that `AGENTS.md` is picked up.
