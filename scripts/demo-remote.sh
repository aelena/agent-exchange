#!/usr/bin/env bash
# The second machine of a two-machine AgentExchange setup: one Node that joins a remote Hub with a one-time code.
# Same behaviour as scripts/demo-remote.ps1, for Linux and macOS. Works from a fresh clone (it publishes what it
# needs to .local/bin/). On Windows use demo-remote.ps1: Git Bash cannot track the Node's Windows process id.
#
# Usage:
#   scripts/demo-remote.sh init [--hub-url URL] [--node-id ID] [--code aexe_...] [--listen URL] [--workspace WS]
#                               [--allow-insecure-http] [--force]
#        (asks for missing values; the code is read without echo, so leave --code out to keep it out of history)
#   scripts/demo-remote.sh start | status | stop
#   scripts/demo-remote.sh configure-claude --agent owner/name [--out file.mcp.json] [--workspace WS]
# Files: .local/remote/node.settings.json, .local/remote/state/ (node token, owner-only), .local/logs/remote-node.log
set -euo pipefail

ACTION="${1:-}"; shift || true
HUB_URL=""; NODE_ID=""; CODE=""; LISTEN="http://127.0.0.1:7101"; WORKSPACE=""; AGENT=""; OUT=""; INSECURE=0; FORCE=0
while [[ $# -gt 0 ]]; do
  case "$1" in
    --hub-url) HUB_URL="$2"; shift ;;
    --node-id) NODE_ID="$2"; shift ;;
    --code) CODE="$2"; shift ;;
    --listen) LISTEN="$2"; shift ;;
    --workspace) WORKSPACE="$2"; shift ;;
    --agent) AGENT="$2"; shift ;;
    --out) OUT="$2"; shift ;;
    --allow-insecure-http) INSECURE=1 ;;
    --force) FORCE=1 ;;
    *) echo "unknown option: $1" >&2; exit 2 ;;
  esac
  shift
done

ROOT="$(cd "$(dirname "${BASH_SOURCE[0]}")/.." && pwd)"
cd "$ROOT"
LOCAL="$ROOT/.local"; REMOTE="$LOCAL/remote"; CONFIG="$REMOTE/node.settings.json"; STATE="$REMOTE/state"
PIDS="$LOCAL/pids"; LOGS="$LOCAL/logs"; PIDFILE="$PIDS/remote-node.pid"
AEX_DLL="$LOCAL/bin/aex/aex.dll"; BRIDGE_DLL="$LOCAL/bin/aex-mcp/aex-mcp.dll"

step() { printf '\033[36m==> %s\033[0m\n' "$1"; }
die() { echo "$1" >&2; exit 1; }

node_pid() {
  [[ -f "$PIDFILE" ]] || return 1
  local pid; pid="$(cat "$PIDFILE")"
  if kill -0 "$pid" 2>/dev/null; then echo "$pid"; else rm -f "$PIDFILE"; return 1; fi
}

publish() {
  if node_pid >/dev/null; then
    step "The Node is running: keeping the current .local/bin/ (stop first to pick up code changes)"; return
  fi
  command -v dotnet >/dev/null || die "The .NET SDK is not installed (dotnet not found). Install the .NET 10 SDK from https://dot.net and retry."
  step "Publishing aex and aex-mcp to .local/bin/ (Release)"
  dotnet publish "$ROOT/src/AgentExchange.Node" -c Release -o "$LOCAL/bin/aex" --nologo -v quiet
  dotnet publish "$ROOT/src/AgentExchange.McpBridge" -c Release -o "$LOCAL/bin/aex-mcp" --nologo -v quiet
}

require_init() {
  [[ -f "$CONFIG" ]] || die "This machine is not enrolled yet: run scripts/demo-remote.sh init first."
  [[ -f "$AEX_DLL" && -f "$BRIDGE_DLL" ]] || publish
}

aex() { dotnet "$AEX_DLL" "$@"; }

ask() { # ask VAR "Prompt"
  local value="${!1}"
  if [[ -z "$value" ]]; then read -rp "$2: " value; fi
  [[ -n "$value" ]] || die "$2 is required."
  printf -v "$1" '%s' "$value"
}

init() {
  ask HUB_URL "Hub URL (e.g. https://aex.example.com)"
  ask NODE_ID "Node id (from the operator, e.g. laptop-maria)"
  if [[ -z "$CODE" ]]; then read -rsp "Enrollment code (aexe_..., input hidden): " CODE; echo; fi
  [[ "$CODE" == aexe_* ]] || die "That is not an enrollment code (it starts with 'aexe_'). Ask the Hub operator for one: aex admin enroll."
  node_pid >/dev/null && die "The Node is running; stop it before re-initialising."
  publish
  mkdir -p "$REMOTE"
  local args=(node init --hub-url "$HUB_URL" --node-id "$NODE_ID" --listen "$LISTEN" --state "$STATE" --config "$CONFIG")
  [[ -n "$WORKSPACE" ]] && args+=(--workspace "$WORKSPACE")
  [[ "$INSECURE" -eq 1 ]] && args+=(--allow-insecure-http)
  [[ "$FORCE" -eq 1 ]] && args+=(--force)
  # The code travels in an environment variable for this one call only: not on a command line, not in history.
  AEX_ENROLLMENT_CODE="$CODE" aex "${args[@]}" || die "aex node init failed; see the message above and docs/REMOTE.md (troubleshooting)."
  echo; echo "Next: scripts/demo-remote.sh start"
}

port_free() { # port_free http://127.0.0.1:7101
  local hostport="${1#http://}"; hostport="${hostport%%/*}"
  ! (exec 3<>"/dev/tcp/${hostport%:*}/${hostport##*:}") 2>/dev/null
}

status() {
  require_init
  if pid="$(node_pid)"; then echo "    process: running (pid $pid)"; else echo "    process: stopped"; fi
  aex node status --config "$CONFIG" || true
}

start() {
  require_init
  if pid="$(node_pid)"; then echo "    Node already running (pid $pid)"; status; return; fi
  publish
  local listen; listen="$(sed -n 's/.*"listenUrl": *"\([^"]*\)".*/\1/p' "$CONFIG")"
  port_free "$listen" || die "The Node's local port ($listen) is in use by another process. Stop that process, or re-run init with --listen http://127.0.0.1:<free port> --force and a new code."
  mkdir -p "$PIDS" "$LOGS"
  step "Starting the Node"
  nohup dotnet "$AEX_DLL" node run --config "$CONFIG" > "$LOGS/remote-node.log" 2>&1 &
  local pid=$!
  echo "$pid" > "$PIDFILE"
  echo "    started (pid $pid, log .local/logs/remote-node.log)"
  for _ in $(seq 1 30); do
    sleep 1
    aex node status --config "$CONFIG" --json >/dev/null 2>&1 && break
    kill -0 "$pid" 2>/dev/null || die "The Node exited; see .local/logs/remote-node.log."
  done
  status
}

stop() {
  if pid="$(node_pid)"; then kill "$pid" && echo "    Node stopped (pid $pid)"; else echo "    Node not running"; fi
  rm -f "$PIDFILE"
}

configure_claude() {
  require_init
  [[ -n "$AGENT" ]] || die "Pass --agent owner/name: one of the agents listed by init (e.g. demo/claude-b)."
  local target="${OUT:-$REMOTE/claude-${AGENT//[^A-Za-z0-9._-]/_}.mcp.json}"
  local args=(configure claude --config "$CONFIG" --agent "$AGENT" --out "$target" --bridge "$BRIDGE_DLL")
  [[ -n "$WORKSPACE" ]] && args+=(--workspace "$WORKSPACE")
  aex "${args[@]}"
  echo "Copy skills/agent-exchange into your project's .claude/skills/ so Claude knows the conventions (docs/REMOTE.md)."
}

case "$ACTION" in
  init) init ;;
  start) start ;;
  status) status ;;
  stop) stop ;;
  configure-claude) configure_claude ;;
  *) echo "usage: $0 init|start|status|stop|configure-claude [options]  (see the header of this script)" >&2; exit 2 ;;
esac
