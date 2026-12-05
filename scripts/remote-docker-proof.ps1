<#
.SYNOPSIS
    Scripted M3-REM-1 + M3-OPS-1 proof without a second PC (docs/REMOTE.md, "Proof without a second PC").

.DESCRIPTION
    Builds the solution, then runs the opt-in system test DockerRemoteTests:
      - Hub + PostgreSQL under Compose (deploy/remote-proof/compose.yaml, project aex-remote-proof), HTTPS with a
        per-run self-signed certificate, restart: unless-stopped, health check;
      - Node A natively on this machine; Node B in a container on an internal network (only https://hub:7443);
      - both enrolled with single-use codes; message, reply, read, ack and claim checks between them;
      - the Hub process is crashed; Compose restarts it; both Nodes recover; another round trip.
    Touches only the aex-remote-proof Compose project; never the demo's containers, volume or ports.

.PARAMETER Keep
    Leave the aex-remote-proof containers running afterwards (then: docker compose -p aex-remote-proof down -v).
#>
[CmdletBinding()]
param(
    [switch]$Keep,
    [string]$Configuration = 'Debug'
)

$ErrorActionPreference = 'Stop'
$Root = Resolve-Path (Join-Path $PSScriptRoot '..')
Set-Location $Root

docker info *> $null
if ($LASTEXITCODE -ne 0) { throw 'Docker is not running (or not installed); start Docker Desktop and retry.' }

Write-Host "==> Building ($Configuration)" -ForegroundColor Cyan
dotnet build (Join-Path $Root 'AgentExchange.slnx') -c $Configuration --nologo -v quiet | Out-Host
if ($LASTEXITCODE -ne 0) { throw 'Build failed' }

Write-Host '==> Running the Docker remote proof (first run builds two images: several minutes)' -ForegroundColor Cyan
$env:AEX_DOCKER_REMOTE = '1'
$env:AEX_DOCKER_REMOTE_KEEP = $(if ($Keep) { '1' } else { '0' })
try {
    dotnet test --project (Join-Path $Root 'tests/AgentExchange.SystemTests') -c $Configuration --no-build -- --filter-class '*DockerRemoteTests' | Out-Host
    $code = $LASTEXITCODE
} finally {
    Remove-Item Env:AEX_DOCKER_REMOTE, Env:AEX_DOCKER_REMOTE_KEEP -ErrorAction SilentlyContinue
}
Write-Host "    report: $(Join-Path $Root '.local/results/e2e.json'); logs: $(Join-Path $Root '.local/remote-proof')"
exit $code
