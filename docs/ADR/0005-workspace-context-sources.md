# ADR-0005 — Jira and Confluence as Hub-side context sources

- **Status:** Accepted
- **Date:** 2026-10-26

## Context

Agents need the story context: summary, acceptance criteria, status and links from Jira. They also need a
shared Confluence **scratchpad** page that the team uses for coordination. The question is where the URLs,
credentials and fetching should live, and how agents learn about them.

## Decision

1. **Configuration is per workspace and lives in the Hub** (`Workspaces:{slug}:Jira`,
   `Workspaces:{slug}:Scratchpad`). Each source has `Mode: off | fake | cloud`. Credentials are referenced
   by environment variable name and never written into a settings file. Nodes and agents never receive URLs
   with credentials, API tokens or account emails.
2. **The Hub fetches and snapshots.** Jira issues matching a JQL query are synced into work items
   (`Source = jira`, upsert only). The scratchpad page is converted to bounded Markdown (≤ 32 KiB) and stored
   in `workspace_sources` with its version, fetch time, status and last error. Snapshots survive Hub
   restarts.
3. **Refresh** happens at Hub start, on an explicit reload (`POST /api/v1/admin/workspaces/{ws}/reload` or
   `aex admin reload`), and periodically. A reload emits `workspace.context_changed`, which reaches Nodes as
   a `NodeConfigChanged` hint.
4. **Agents read through MCP tools.**
   - `workspace_info` returns the workspace, the Jira project and base URL for links, and the scratchpad's
     title, URL, version and freshness.
   - `workspace_scratchpad` returns the content.
   - `work_list` and `work_get_context` carry the Jira fields.
   - The bridge's server instructions name both sources.
5. **Read-only in M3.** Writing Jira comments or editing the scratchpad comes later, behind policy and
   human confirmation.
6. **Content is untrusted.** Jira and Confluence text can be written by anyone with access, so tool results
   carry the same untrusted-content notice as messages.
7. **Failure isolation.** A source failure never affects messaging or claims. Agents get the last good
   snapshot marked `stale`, together with the error.

## Alternatives rejected

- **Agents call Jira and Confluence directly**, through their own MCP servers. That spreads credentials to
  every machine, makes each agent's view of the story differ, and leaves no common snapshot to reason about.
- **Fetching on every request.** That is slow, rate-limited, and fails outright during an outage; a snapshot
  with freshness information is better.
