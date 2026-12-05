<#
.SYNOPSIS
    One-machine AgentExchange demo: PostgreSQL (Docker) + Hub + two independent Nodes.

.DESCRIPTION
    Start   Publish Hub, Node (aex) and MCP bridge (aex-mcp) to .local/bin/, start PostgreSQL, the Hub (:7000),
            Node A (:7101) and Node B (:7102) from there. Seeds on first run. Because the demo runs from
            .local/bin/, building the solution while it runs does not hit locked files.
    Seed    Idempotently create workspace demo-engineering, agents demo/claude-a|b, nodes, work item DEMO-142.
    Status  Show processes, Hub health and both Nodes' status.
    Test    Build and run the deterministic two-node / two-simulator end-to-end suite from the test project's own
            build (own ports, own database; independent of .local/bin/).
    Stop    Stop Nodes and Hub started by this script (by recorded PID only); data is preserved.
    Reset   Stop everything and DELETE local demo state (.local/) and the demo database volume. Needs -Force.

    Everything generated (secrets, state, logs, PIDs, results) lives under .local/ (gitignored).
#>
[CmdletBinding()]
param(
    [Parameter(Mandatory)][ValidateSet('Start', 'Seed', 'Status', 'Test', 'Stop', 'Reset')]
    [string]$Action,
    [switch]$Force,
    [string]$Configuration = 'Debug'
)

$ErrorActionPreference = 'Stop'
$Root = Resolve-Path (Join-Path $PSScriptRoot '..')
Set-Location $Root

$Local = Join-Path $Root '.local'
$Pids = Join-Path $Local 'pids'
$Logs = Join-Path $Local 'logs'
$Examples = Join-Path $Root 'examples/local-dual-node'
$HubSettings = Join-Path $Examples 'hub.settings.example.json'
$NodeConfigs = @{
    'node-a' = Join-Path $Examples 'node-a.settings.example.json'
    'node-b' = Join-Path $Examples 'node-b.settings.example.json'
}
$Fixture = Join-Path $Examples 'work-item-demo.json'
$HubUrl = 'http://127.0.0.1:7000'
$Ports = @{ hub = 7000; 'node-a' = 7101; 'node-b' = 7102 }
# The demo runs from published copies so `dotnet build` keeps working while it runs (no locked bin/ files).
$Published = Join-Path $Local 'bin'
$Projects = @{
    hub       = 'src/AgentExchange.Hub'
    aex       = 'src/AgentExchange.Node'
    'aex-mcp' = 'src/AgentExchange.McpBridge'
}
$Bin = @{
    hub       = Join-Path $Published 'hub/AgentExchange.Hub.dll'
    aex       = Join-Path $Published 'aex/aex.dll'
    'aex-mcp' = Join-Path $Published 'aex-mcp/aex-mcp.dll'
}

function Write-Step([string]$Message) { Write-Host "==> $Message" -ForegroundColor Cyan }

function Get-AdminToken {
    $path = Join-Path $Local 'hub/admin.token'
    if (-not (Test-Path $path)) {
        New-Item -ItemType Directory -Force (Split-Path $path) | Out-Null
        $bytes = [byte[]]::new(32)
        [System.Security.Cryptography.RandomNumberGenerator]::Fill($bytes)
        Set-Content -Path $path -Value ([Convert]::ToBase64String($bytes)) -NoNewline
    }
    (Get-Content $path -Raw).Trim()
}

function Get-TrackedProcess([string]$Name) {
    $file = Join-Path $Pids "$Name.pid"
    if (-not (Test-Path $file)) { return $null }
    $processId = [int](Get-Content $file -Raw)
    $process = Get-Process -Id $processId -ErrorAction SilentlyContinue
    if ($null -eq $process) { Remove-Item $file -Force; return $null }
    $process
}

function Test-PortFree([int]$Port) {
    $listener = [System.Net.Sockets.TcpListener]::new([System.Net.IPAddress]::Loopback, $Port)
    try { $listener.Start(); $listener.Stop(); $true } catch { $false }
}

function Start-Tracked([string]$Name, [string[]]$Arguments, [hashtable]$Environment = @{}, [string]$WorkingDirectory = $Root) {
    if (Get-TrackedProcess $Name) { Write-Host "    $Name already running"; return }
    if (-not (Test-PortFree $Ports[$Name])) {
        throw "Port $($Ports[$Name]) for $Name is in use by another process. Free it (or stop the other demo) and retry."
    }
    foreach ($key in $Environment.Keys) { Set-Item -Path "Env:$key" -Value $Environment[$key] }
    # Start-Process does not quote array elements; paths here may contain spaces.
    $argumentLine = ($Arguments | ForEach-Object { '"' + ($_ -replace '"', '\"') + '"' }) -join ' '
    $process = Start-Process -FilePath 'dotnet' -ArgumentList $argumentLine -PassThru -WindowStyle Hidden -WorkingDirectory $WorkingDirectory `
        -RedirectStandardOutput (Join-Path $Logs "$Name.log") -RedirectStandardError (Join-Path $Logs "$Name.err.log")
    foreach ($key in $Environment.Keys) { Remove-Item -Path "Env:$key" -ErrorAction SilentlyContinue }
    Set-Content -Path (Join-Path $Pids "$Name.pid") -Value $process.Id -NoNewline
    Write-Host "    $Name started (pid $($process.Id), log .local/logs/$Name.log)"
}

function Wait-HubReady([int]$Seconds = 60) {
    for ($i = 0; $i -lt $Seconds; $i++) {
        try { if ((Invoke-WebRequest "$HubUrl/health/ready" -UseBasicParsing -TimeoutSec 2).StatusCode -eq 200) { return } } catch { }
        Start-Sleep -Seconds 1
    }
    throw "Hub did not become ready within $Seconds s; see .local/logs/hub.log"
}

function Invoke-Aex([string[]]$Arguments) {
    if (-not (Test-Path $Bin.aex)) { throw "aex is not published yet ($($Bin.aex)); run: scripts/demo-local.ps1 -Action Start" }
    & dotnet $Bin.aex @Arguments | Out-Host
    return $LASTEXITCODE
}

function Invoke-Build {
    Write-Step 'Building'
    dotnet build (Join-Path $Root 'AgentExchange.slnx') -c $Configuration --nologo -v quiet | Out-Host
    if ($LASTEXITCODE -ne 0) { throw 'Build failed' }
}

function Test-AnyRunning { foreach ($name in 'hub', 'node-a', 'node-b') { if (Get-TrackedProcess $name) { return $true } }; $false }

function Invoke-Publish {
    if (Test-AnyRunning) {
        Write-Step 'Demo processes are running: keeping the current .local/bin/ (Stop first to pick up code changes)'
        return
    }
    Write-Step 'Publishing Hub, aex and aex-mcp to .local/bin/ (Release)'
    foreach ($name in 'hub', 'aex', 'aex-mcp') {
        dotnet publish (Join-Path $Root $Projects[$name]) -c Release -o (Join-Path $Published $name) --nologo -v quiet | Out-Host
        if ($LASTEXITCODE -ne 0) { throw "Publishing $name failed (see the output above)" }
    }
}

function Start-Database {
    Write-Step 'Starting PostgreSQL (docker compose)'
    docker compose up -d db --wait | Out-Host
    if ($LASTEXITCODE -ne 0) { throw 'docker compose failed; is Docker running?' }
}

function Invoke-Seed {
    Write-Step 'Seeding demo workspace, agents, nodes and DEMO-142'
    $env:AEX_ADMIN_TOKEN = Get-AdminToken
    try {
        $code = Invoke-Aex @('admin', 'seed', '--hub-url', $HubUrl, '--fixture', $Fixture, '--node-config', $NodeConfigs['node-a'], $NodeConfigs['node-b'])
        if ($code -ne 0) { throw "Seed failed (exit $code)" }
    } finally { Remove-Item Env:AEX_ADMIN_TOKEN -ErrorAction SilentlyContinue }
}

function Start-Demo {
    New-Item -ItemType Directory -Force $Pids, $Logs | Out-Null
    Invoke-Publish
    Start-Database
    Write-Step 'Starting Hub'
    # Run the Hub from its publish folder so its content root (appsettings, static files) is the published one.
    Start-Tracked 'hub' @($Bin.hub, '--settings', $HubSettings, '--urls', $HubUrl) @{ AEX_ADMIN_TOKEN = (Get-AdminToken) } (Split-Path $Bin.hub)
    Wait-HubReady
    if (-not (Test-Path (Join-Path $Local 'node-a/node.token')) -or -not (Test-Path (Join-Path $Local 'node-b/node.token'))) { Invoke-Seed }
    Write-Step 'Starting Nodes'
    foreach ($name in 'node-a', 'node-b') { Start-Tracked $name @($Bin.aex, 'node', 'run', '--config', $NodeConfigs[$name]) }
    Start-Sleep -Seconds 3
    Show-Status
}

function Show-Status {
    Write-Step 'Processes'
    foreach ($name in 'hub', 'node-a', 'node-b') {
        $p = Get-TrackedProcess $name
        Write-Host ("    {0,-7} {1}" -f $name, $(if ($p) { "running (pid $($p.Id))" } else { 'stopped' }))
    }
    Write-Step 'Hub'
    try { $r = Invoke-WebRequest "$HubUrl/health/ready" -UseBasicParsing -TimeoutSec 3; Write-Host "    $HubUrl ready: $($r.Content)" }
    catch { Write-Host "    $HubUrl not ready" }
    foreach ($name in 'node-a', 'node-b') {
        Write-Step $name
        Invoke-Aex @('node', 'status', '--config', $NodeConfigs[$name]) | Out-Null
    }
}

function Stop-Demo {
    Write-Step 'Stopping (data preserved)'
    foreach ($name in 'node-a', 'node-b', 'hub') {
        $p = Get-TrackedProcess $name
        if ($p) { Stop-Process -Id $p.Id -Force; Write-Host "    $name stopped (pid $($p.Id))" }
        Remove-Item (Join-Path $Pids "$name.pid") -ErrorAction SilentlyContinue
    }
}

function Reset-Demo {
    if (-not $Force) {
        Write-Host 'Reset deletes: .local/ (node identities, grants, cursors, logs, results) and the docker volume agentexchange_aex-db (all Hub data).' -ForegroundColor Yellow
        Write-Host 'Re-run with -Force to confirm.' -ForegroundColor Yellow
        exit 1
    }
    Stop-Demo
    Write-Step 'Removing demo database volume and .local/'
    docker compose down -v | Out-Host
    if (Test-Path $Local) { Remove-Item -Recurse -Force $Local }
    Write-Host '    reset complete'
}

function Invoke-Test {
    Invoke-Build
    Write-Step 'Running deterministic two-node end-to-end suite (no LLM, no Jira)'
    dotnet test --project (Join-Path $Root 'tests/AgentExchange.SystemTests') -c $Configuration --no-build | Out-Host
    $code = $LASTEXITCODE
    $report = Join-Path $Local 'results/e2e.json'
    if (Test-Path $report) { Write-Host "    report: $report" }
    exit $code
}

switch ($Action) {
    'Start' { Start-Demo }
    'Seed' { Invoke-Seed }
    'Status' { Show-Status }
    'Test' { Invoke-Test }
    'Stop' { Stop-Demo }
    'Reset' { Reset-Demo }
}

exit 0
