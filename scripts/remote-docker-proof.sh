#!/usr/bin/env bash
# Scripted M3-REM-1 + M3-OPS-1 proof without a second PC (docs/REMOTE.md, "Proof without a second PC").
# Builds the solution, then runs the opt-in system test DockerRemoteTests:
#   - Hub + PostgreSQL under Compose (deploy/remote-proof/compose.yaml, project aex-remote-proof), HTTPS with a
#     per-run self-signed certificate, restart: unless-stopped, health check;
#   - Node A natively on this machine; Node B in a container on an internal network (only https://hub:7443);
#   - both enrolled with single-use codes; message, reply, read, ack and claim checks between them;
#   - the Hub process is crashed; Compose restarts it; both Nodes recover; another round trip.
# Usage: scripts/remote-docker-proof.sh [--keep] [--configuration Debug|Release]
#   --keep  leave the aex-remote-proof containers running afterwards (inspect, then: docker compose -p aex-remote-proof down -v)
# Touches only the aex-remote-proof Compose project; never the demo's containers, volume or ports.
set -euo pipefail

CONFIGURATION=Debug; KEEP=0
while [[ $# -gt 0 ]]; do
  case "$1" in
    --keep) KEEP=1 ;;
    --configuration) CONFIGURATION="$2"; shift ;;
    *) echo "unknown option: $1" >&2; exit 2 ;;
  esac
  shift
done

ROOT="$(cd "$(dirname "${BASH_SOURCE[0]}")/.." && pwd)"
cd "$ROOT"
docker info >/dev/null 2>&1 || { echo "Docker is not running (or not installed); start Docker and retry." >&2; exit 1; }

printf '\033[36m==> %s\033[0m\n' "Building ($CONFIGURATION)"
dotnet build "$ROOT/AgentExchange.slnx" -c "$CONFIGURATION" --nologo -v quiet

printf '\033[36m==> %s\033[0m\n' "Running the Docker remote proof (first run builds two images: several minutes)"
set +e
AEX_DOCKER_REMOTE=1 AEX_DOCKER_REMOTE_KEEP="$KEEP" dotnet test --project "$ROOT/tests/AgentExchange.SystemTests" -c "$CONFIGURATION" --no-build \
  -- --filter-class "*DockerRemoteTests"
code=$?
set -e
echo "    report: $ROOT/.local/results/e2e.json; logs: $ROOT/.local/remote-proof/"
exit "$code"
