#!/usr/bin/env bash
# Join the team's AgentExchange Hub from this Mac (or Linux box) and start Claude Code as your agent.
# Guide: docs/TEAM.md. Same behaviour as scripts/aex-team.ps1; works with the bash 3.2 that macOS ships.
#
#   bash scripts/aex-team.sh setup --node laptop-alex --agent aex/claude-alex --ssh alex@server  # once; asks for code + chat token
#   bash scripts/aex-team.sh setup --node laptop-alex --agent aex/claude-alex --hub-url https://aex.example.com
#   bash scripts/aex-team.sh claude [--folder ~/code/project] [--agent aex/claude-alex]          # every day
#   bash scripts/aex-team.sh codex [--folder …] | grok [--folder …]                              # same, with OpenAI Codex / xAI Grok Build
#   bash scripts/aex-team.sh chat [--new-token]                                                  # chat room, token on the clipboard
#   bash scripts/aex-team.sh update                                                              # git pull, rebuild, restart the Node
#   bash scripts/aex-team.sh status | start | stop
#
# Files: .local/team/ (team.conf, node.settings.json, state/ with the node token, claude-*.mcp.json, logs/).
# Nothing here prints or stores the enrollment code or the node token in plain sight.
set -euo pipefail

ACTION="${1:-}"; shift || true
NODE=""; AGENT=""; SSH_TARGET=""; HUB=""; FOLDER=""; NEW_TOKEN=0
while [[ $# -gt 0 ]]; do
  case "$1" in
    --node) NODE="$2"; shift ;;
    --agent) AGENT="$2"; shift ;;
    --ssh) SSH_TARGET="$2"; shift ;;
    --hub-url) HUB="$2"; shift ;;
    --folder) FOLDER="$2"; shift ;;
    --new-token) NEW_TOKEN=1 ;;
    *) echo "unknown option: $1 (see the top of this script)" >&2; exit 2 ;;
  esac
  shift
done

ROOT="$(cd "$(dirname "${BASH_SOURCE[0]}")/.." && pwd)"
TEAM="$ROOT/.local/team"; CONF="$TEAM/team.conf"; NODE_CONFIG="$TEAM/node.settings.json"; LOGS="$TEAM/logs"
AEX="$TEAM/bin/aex/aex.dll"; BRIDGE="$TEAM/bin/aex-mcp/aex-mcp.dll"   # own copy, never the demo's .local/bin
WORKSPACE="aex-engineering"; TUNNEL_PORT=7900; TUNNEL_URL="http://127.0.0.1:$TUNNEL_PORT"
LISTEN="http://127.0.0.1:7131"   # this Node's local API; 7101/7102 are left to the demo
START_PROMPT="Start of shift: handle what is waiting for you on AgentExchange as your instructions describe, then tell me briefly what you did."

step() { printf '\033[36m==> %s\033[0m\n' "$1"; }
die() { printf '\033[31m%s\033[0m\n' "$1" >&2; exit 1; }
safe() { printf '%s' "$1" | tr -c 'A-Za-z0-9._-' '_'; }

read_conf() {
  [[ -f "$CONF" ]] || die "This computer is not set up yet: run scripts/aex-team.sh setup first (docs/TEAM.md)."
  # shellcheck disable=SC1090
  . "$CONF"
}

hub_ok() { curl -fsS --max-time 3 "$1/health/ready" >/dev/null 2>&1; }

tracked() { # tracked node|tunnel -> prints the pid if that process is alive
  local f="$TEAM/$1.pid"
  [[ -f "$f" ]] || return 1
  local pid; pid="$(cat "$f")"
  if kill -0 "$pid" 2>/dev/null; then echo "$pid"; else rm -f "$f"; return 1; fi
}

connect_hub() { # connect_hub URL SSH_TARGET
  hub_ok "$1" && return 0
  [[ -n "$2" ]] || die "The Hub at $1 does not answer. Check the address and your internet connection."
  command -v ssh >/dev/null || die "ssh is not installed."
  step "Opening the SSH tunnel to the Hub ($2, local port $TUNNEL_PORT)"
  mkdir -p "$LOGS"
  nohup ssh -N -o ExitOnForwardFailure=yes -o ServerAliveInterval=30 -o BatchMode=yes \
    -L "$TUNNEL_PORT:127.0.0.1:7000" "$2" > "$LOGS/tunnel.log" 2>&1 &
  echo $! > "$TEAM/tunnel.pid"
  for _ in $(seq 1 20); do hub_ok "$1" && return 0; sleep 1; done
  die "The tunnel did not come up. Try 'ssh $2' by hand: it must log in without a password prompt. Details: $LOGS/tunnel.log"
}

require_dotnet() {
  if ! command -v dotnet >/dev/null || ! dotnet --list-sdks 2>/dev/null | grep -qE '^[1-9][0-9]+\.'; then
    die "The .NET 10 SDK is missing: install it from https://dot.net (or 'brew install --cask dotnet-sdk'), open a new terminal, retry."
  fi
}

publish() {
  if tracked node >/dev/null; then step "The Node is running: keeping the installed programs"; return; fi
  require_dotnet
  step "Building the AgentExchange programs (aex, aex-mcp) into .local/team/bin"
  if ! dotnet publish "$ROOT/src/AgentExchange.Node" -c Release -o "$(dirname "$AEX")" --nologo -v quiet \
    || ! dotnet publish "$ROOT/src/AgentExchange.McpBridge" -c Release -o "$(dirname "$BRIDGE")" --nologo -v quiet; then
    die "Build failed (see above). If a file is in use, close your Claude sessions and retry."
  fi
}

read_secret() { # read_secret ENV_NAME "Prompt" -> prints the value
  local value="${!1:-}"
  if [[ -z "$value" ]]; then read -rsp "$2: " value; echo >&2; fi
  printf '%s' "$value" | tr -d '[:space:]'
}

port_free() { # port_free http://127.0.0.1:7131
  local hostport="${1#http://}"; hostport="${hostport%%/*}"
  ! (exec 3<>"/dev/tcp/${hostport%:*}/${hostport##*:}") 2>/dev/null
}

start_node() {
  tracked node >/dev/null && return 0
  [[ -f "$AEX" ]] || publish
  port_free "$LISTEN" || die "Port ${LISTEN##*:} is in use by another program; stop it and retry."
  step "Starting your Node"
  mkdir -p "$LOGS"
  nohup dotnet "$AEX" node run --config "$NODE_CONFIG" > "$LOGS/node.log" 2>&1 &
  local pid=$!
  echo "$pid" > "$TEAM/node.pid"
  for _ in $(seq 1 30); do
    sleep 1
    dotnet "$AEX" node status --config "$NODE_CONFIG" --json >/dev/null 2>&1 && return 0
    kill -0 "$pid" 2>/dev/null || die "The Node stopped; see $LOGS/node.log."
  done
  die "The Node did not report online within 30 s; see $LOGS/node.log."
}

configure_agent() { # configure_agent AGENT -> prints the MCP config path
  local out; out="$TEAM/claude-$(safe "$1").mcp.json"
  if [[ ! -f "$out" ]]; then
    dotnet "$AEX" configure claude --config "$NODE_CONFIG" --agent "$1" --workspace "$WORKSPACE" \
      --label "$(hostname -s) claude" --out "$out" --bridge "$BRIDGE" >/dev/null \
      || die "Could not configure Claude for $1 (is it one of the agents your Node may host? See 'status')."
  fi
  echo "$out"
}

setup() {
  [[ -n "$NODE" && -n "$AGENT" ]] || die "Usage: setup --node <node id> --agent <agent id> (--ssh <ssh login> | --hub-url <https://...>). Your operator sends you these values."
  [[ -n "$SSH_TARGET" || -n "$HUB" ]] || die "Pass --ssh <ssh login for the server> or --hub-url <public Hub address>."
  local hub="${HUB%/}"; [[ -n "$hub" ]] || hub="$TUNNEL_URL"
  require_dotnet
  command -v claude >/dev/null || printf '\033[33m    Note: Claude Code (claude) is not on PATH yet; install it before the claude step.\033[0m\n'
  local code; code="$(read_secret AEX_ENROLLMENT_CODE "Enrollment code from your operator (aexe_..., input hidden)")"
  [[ "$code" == aexe_* ]] || die "That is not an enrollment code (it starts with aexe_). Ask your operator for a new one."
  local chat; chat="$(read_secret AEX_CHAT_TOKEN "Chat-room token from your operator (aexh_..., input hidden; Enter to skip)")"
  [[ -z "$chat" || "$chat" == aexh_* ]] || die "That is not a chat-room token (it starts with aexh_)."
  mkdir -p "$TEAM"
  local pid; if pid="$(tracked node)"; then kill "$pid"; rm -f "$TEAM/node.pid"; fi
  printf 'HUB_URL=%q\nSSH=%q\nNODE_ID=%q\nAGENT=%q\n' "$hub" "$SSH_TARGET" "$NODE" "$AGENT" > "$CONF"
  connect_hub "$hub" "$SSH_TARGET"
  publish
  step "Enrolling this computer as $NODE"
  # The code travels in an environment variable for this one call only: not on a command line, not in history.
  local init_out
  if ! init_out="$(AEX_ENROLLMENT_CODE="$code" dotnet "$AEX" node init --hub-url "$hub" --node-id "$NODE" --listen "$LISTEN" \
      --state "$TEAM/state" --config "$NODE_CONFIG" --workspace "$WORKSPACE" --device-alias "$(hostname -s)" --force 2>&1)"; then
    echo "$init_out"
    die "Enrollment failed (see above). Codes work once and expire; ask your operator for a new one."
  fi
  echo "    enrolled; your Node may host: $AGENT"
  # The chat-room token sits next to the node token, in the Node's private state folder.
  if [[ -n "$chat" ]]; then (umask 077; printf '%s' "$chat" > "$TEAM/state/chat.token"); echo "    chat-room token saved (use: chat)"; fi
  rm -f "$TEAM"/claude-*.json
  start_node
  configure_agent "$AGENT" >/dev/null
  printf '\n\033[32mDone. Every day: scripts/aex-team.sh claude --folder <your project folder>\033[0m\n'
}

run_claude() {
  local cli_agent="$AGENT"
  read_conf
  local agent="${cli_agent:-$AGENT}"
  local dir; dir="$(cd "${FOLDER:-$PWD}" && pwd)"
  command -v claude >/dev/null || die "Claude Code (claude) is not installed: https://claude.com/claude-code"
  connect_hub "$HUB_URL" "$SSH"
  start_node
  local mcp; mcp="$(configure_agent "$agent")"
  local hooks="${mcp%.mcp.json}.hooks.json"
  if [[ ! -d "$dir/.claude/skills/agent-exchange" ]]; then
    step "Adding the agent-exchange skill to $dir/.claude/skills"
    mkdir -p "$dir/.claude/skills"
    cp -R "$ROOT/skills/agent-exchange" "$dir/.claude/skills/"
  fi
  step "Starting Claude Code as $agent in $dir"
  cd "$dir"
  exec claude --mcp-config "$mcp" --settings "$hooks" "$START_PROMPT"
}

other_client() { # other_client codex|grok
  local client="$1" cli_agent="$AGENT"
  read_conf
  local agent="${cli_agent:-$AGENT}"
  local dir; dir="$(cd "${FOLDER:-$PWD}" && pwd)"
  command -v "$client" >/dev/null || die "$client is not installed or not on PATH."
  connect_hub "$HUB_URL" "$SSH"
  start_node
  step "Writing the AgentExchange MCP server into $dir/.$client/config.toml"
  dotnet "$AEX" configure "$client" --config "$NODE_CONFIG" --agent "$agent" --workspace "$WORKSPACE" --folder "$dir" \
    --bridge "$BRIDGE" --label "$(hostname -s) $client" >/dev/null || die "Could not configure $client for $agent."
  if [[ ! -f "$dir/AGENTS.md" ]]; then
    cp "$ROOT/AGENTS.md" "$dir/AGENTS.md"
    echo "    copied AGENTS.md (the team's conventions) into $dir"
  fi
  printf '\033[33m    Not yet for this client: waking on new mail and token tracking. Ask the agent to call message_catch_up.\033[0m\n'
  step "Starting $client as $agent in $dir"
  cd "$dir"
  if [[ "$client" == codex ]]; then exec codex "$START_PROMPT"; fi
  printf '\033[32mFirst prompt to paste: %s\033[0m\n' "$START_PROMPT"
  exec grok
}

chat() {
  read_conf
  connect_hub "$HUB_URL" "$SSH"
  local token_file="$TEAM/state/chat.token"
  if [[ "$NEW_TOKEN" -eq 1 || ! -f "$token_file" ]]; then
    local chat; chat="$(read_secret AEX_CHAT_TOKEN "Chat-room token from your operator (aexh_..., input hidden)")"
    [[ "$chat" == aexh_* ]] || die "That is not a chat-room token (it starts with aexh_). Ask your operator for one."
    (umask 077; printf '%s' "$chat" > "$token_file")
  fi
  if command -v pbcopy >/dev/null; then pbcopy < "$token_file"
  elif command -v wl-copy >/dev/null; then wl-copy < "$token_file"
  elif command -v xclip >/dev/null; then xclip -selection clipboard < "$token_file"
  else die "No clipboard tool found; your token is in $token_file"; fi
  printf '\033[32mYour chat-room token is on the clipboard: paste it into the login box.\033[0m\n'
  if command -v open >/dev/null; then open "$HUB_URL/ui"; elif command -v xdg-open >/dev/null; then xdg-open "$HUB_URL/ui"; else echo "Open $HUB_URL/ui"; fi
}

update() {
  read_conf
  step "Getting the latest version (git pull)"
  git -C "$ROOT" pull --ff-only || die "git pull failed (see above). Commit or stash your local changes, then retry."
  local pid; if pid="$(tracked node)"; then kill "$pid"; rm -f "$TEAM/node.pid"; sleep 1; fi
  publish
  connect_hub "$HUB_URL" "$SSH"
  start_node
  dotnet "$AEX" node status --config "$NODE_CONFIG"
  printf '\033[32mUpdated. Restart open Claude sessions to use the new version.\033[0m\n'
}

status() {
  read_conf
  if hub_ok "$HUB_URL"; then echo "Hub     $HUB_URL  reachable"
  else echo "Hub     $HUB_URL  NOT reachable$([[ -n "$SSH" ]] && echo ' (run start to open the tunnel)')"; fi
  if tracked node >/dev/null; then dotnet "$AEX" node status --config "$NODE_CONFIG"; else echo "Node    stopped (run start or claude)"; fi
}

start() { read_conf; connect_hub "$HUB_URL" "$SSH"; start_node; dotnet "$AEX" node status --config "$NODE_CONFIG"; }

stop() {
  local pid
  for n in node tunnel; do
    if pid="$(tracked "$n")"; then kill "$pid"; rm -f "$TEAM/$n.pid"; echo "    $n stopped"; fi
  done
}

case "$ACTION" in
  setup) setup ;;
  start) start ;;
  claude) run_claude ;;
  codex) other_client codex ;;
  grok) other_client grok ;;
  chat) chat ;;
  update) update ;;
  status) status ;;
  stop) stop ;;
  *) echo "usage: $0 setup|claude|codex|grok|chat|update|status|start|stop [options]  (see docs/TEAM.md)" >&2; exit 2 ;;
esac
