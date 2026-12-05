#!/usr/bin/env bash
# One-machine AgentExchange demo: PostgreSQL (Docker) + Hub + two independent Nodes.
# Usage: scripts/demo-local.sh start|seed|status|test|stop|reset [--force] [--configuration Debug|Release]
# Same behaviour as scripts/demo-local.ps1. Everything generated lives under .local/ (gitignored).
# start publishes Hub, aex and aex-mcp to .local/bin/ and runs from there, so building while the demo runs works.
# test builds and runs the system tests from the test project's own build.
set -euo pipefail

ACTION="${1:-}"; shift || true
FORCE=0; CONFIGURATION=Debug
while [[ $# -gt 0 ]]; do
  case "$1" in
    --force) FORCE=1 ;;
    --configuration) CONFIGURATION="$2"; shift ;;
    *) echo "unknown option: $1" >&2; exit 2 ;;
  esac
  shift
done

ROOT="$(cd "$(dirname "${BASH_SOURCE[0]}")/.." && pwd)"
cd "$ROOT"
LOCAL="$ROOT/.local"; PIDS="$LOCAL/pids"; LOGS="$LOCAL/logs"
EX="$ROOT/examples/local-dual-node"
HUB_SETTINGS="$EX/hub.settings.example.json"
FIXTURE="$EX/work-item-demo.json"
HUB_URL="http://127.0.0.1:7000"
# The demo runs from published copies so `dotnet build` keeps working while it runs.
PUBLISHED="$LOCAL/bin"
HUB_DLL="$PUBLISHED/hub/AgentExchange.Hub.dll"
AEX_DLL="$PUBLISHED/aex/aex.dll"

node_config() { echo "$EX/$1.settings.example.json"; }
port_of() { case "$1" in hub) echo 7000 ;; node-a) echo 7101 ;; node-b) echo 7102 ;; esac; }
step() { printf '\033[36m==> %s\033[0m\n' "$1"; }

admin_token() {
  local f="$LOCAL/hub/admin.token"
  if [[ ! -f "$f" ]]; then
    mkdir -p "$(dirname "$f")"; umask 077
    head -c 32 /dev/urandom | base64 | tr -d '\n' > "$f"
  fi
  cat "$f"
}

tracked_pid() {
  local f="$PIDS/$1.pid"
  [[ -f "$f" ]] || return 1
  local pid; pid="$(cat "$f")"
  if kill -0 "$pid" 2>/dev/null; then echo "$pid"; else rm -f "$f"; return 1; fi
}

port_free() {
  ! (exec 3<>"/dev/tcp/127.0.0.1/$1") 2>/dev/null
}

start_tracked() {
  local name="$1"; shift
  if pid="$(tracked_pid "$name")"; then echo "    $name already running (pid $pid)"; return; fi
  if ! port_free "$(port_of "$name")"; then
    echo "Port $(port_of "$name") for $name is in use by another process. Free it (or stop the other demo) and retry." >&2; exit 1
  fi
  local dir="${WORKDIR:-$ROOT}"
  (cd "$dir" && exec nohup "$@" > "$LOGS/$name.log" 2>&1) &
  echo $! > "$PIDS/$name.pid"
  echo "    $name started (pid $!, log .local/logs/$name.log)"
}

wait_hub_ready() {
  for _ in $(seq 1 60); do
    curl -sf "$HUB_URL/health/ready" >/dev/null 2>&1 && return 0
    sleep 1
  done
  echo "Hub did not become ready within 60 s; see .local/logs/hub.log" >&2; exit 1
}

aex() {
  [[ -f "$AEX_DLL" ]] || { echo "aex is not published yet ($AEX_DLL); run: scripts/demo-local.sh start" >&2; return 1; }
  dotnet "$AEX_DLL" "$@"
}

any_running() {
  local name
  for name in hub node-a node-b; do tracked_pid "$name" >/dev/null && return 0; done
  return 1
}

publish() {
  if any_running; then
    step "Demo processes are running: keeping the current .local/bin/ (stop first to pick up code changes)"
    return
  fi
  step "Publishing Hub, aex and aex-mcp to .local/bin/ (Release)"
  dotnet publish "$ROOT/src/AgentExchange.Hub" -c Release -o "$PUBLISHED/hub" --nologo -v quiet
  dotnet publish "$ROOT/src/AgentExchange.Node" -c Release -o "$PUBLISHED/aex" --nologo -v quiet
  dotnet publish "$ROOT/src/AgentExchange.McpBridge" -c Release -o "$PUBLISHED/aex-mcp" --nologo -v quiet
}

build() {
  step "Building"
  dotnet build "$ROOT/AgentExchange.slnx" -c "$CONFIGURATION" --nologo -v quiet
}

start_db() {
  step "Starting PostgreSQL (docker compose)"
  docker compose up -d db --wait
}

seed() {
  step "Seeding demo workspace, agents, nodes and DEMO-142"
  AEX_ADMIN_TOKEN="$(admin_token)" aex admin seed --hub-url "$HUB_URL" --fixture "$FIXTURE" \
    --node-config "$(node_config node-a)" "$(node_config node-b)"
}

status() {
  step "Processes"
  for name in hub node-a node-b; do
    if pid="$(tracked_pid "$name")"; then printf '    %-7s running (pid %s)\n' "$name" "$pid"; else printf '    %-7s stopped\n' "$name"; fi
  done
  step "Hub"
  if body="$(curl -sf "$HUB_URL/health/ready")"; then echo "    $HUB_URL ready: $body"; else echo "    $HUB_URL not ready"; fi
  for name in node-a node-b; do
    step "$name"
    aex node status --config "$(node_config "$name")" || true
  done
}

start() {
  mkdir -p "$PIDS" "$LOGS"
  publish
  start_db
  step "Starting Hub"
  export AEX_ADMIN_TOKEN; AEX_ADMIN_TOKEN="$(admin_token)"
  # From its publish folder, so the Hub's content root (appsettings, static files) is the published one.
  WORKDIR="$PUBLISHED/hub" start_tracked hub dotnet "$HUB_DLL" --settings "$HUB_SETTINGS" --urls "$HUB_URL"
  unset AEX_ADMIN_TOKEN
  wait_hub_ready
  if [[ ! -f "$LOCAL/node-a/node.token" || ! -f "$LOCAL/node-b/node.token" ]]; then seed; fi
  step "Starting Nodes"
  for name in node-a node-b; do
    start_tracked "$name" dotnet "$AEX_DLL" node run --config "$(node_config "$name")"
  done
  sleep 3
  status
}

stop() {
  step "Stopping (data preserved)"
  for name in node-a node-b hub; do
    if pid="$(tracked_pid "$name")"; then kill "$pid" && echo "    $name stopped (pid $pid)"; fi
    rm -f "$PIDS/$name.pid"
  done
}

reset() {
  if [[ "$FORCE" -ne 1 ]]; then
    echo "Reset deletes: .local/ (node identities, grants, cursors, logs, results) and the docker volume agentexchange_aex-db (all Hub data)." >&2
    echo "Re-run with --force to confirm." >&2
    exit 1
  fi
  stop
  step "Removing demo database volume and .local/"
  docker compose down -v
  rm -rf "$LOCAL"
  echo "    reset complete"
}

run_tests() {
  build
  step "Running deterministic two-node end-to-end suite (no LLM, no Jira)"
  set +e
  dotnet test --project "$ROOT/tests/AgentExchange.SystemTests" -c "$CONFIGURATION" --no-build
  code=$?
  set -e
  [[ -f "$LOCAL/results/e2e.json" ]] && echo "    report: $LOCAL/results/e2e.json"
  exit "$code"
}

case "$ACTION" in
  start) start ;;
  seed) seed ;;
  status) status ;;
  test) run_tests ;;
  stop) stop ;;
  reset) reset ;;
  *) echo "usage: $0 start|seed|status|test|stop|reset [--force] [--configuration Debug|Release]" >&2; exit 2 ;;
esac
