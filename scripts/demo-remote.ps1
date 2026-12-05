<#
.SYNOPSIS
    The second machine of a two-machine AgentExchange setup: one Node that joins a remote Hub with a one-time code.

.DESCRIPTION
    Init             Publish aex and aex-mcp to .local/bin/, then redeem the enrollment code the Hub operator gave you
                     (aex node init). Writes .local/remote/node.settings.json and the node token under
                     .local/remote/state/ (owner-only). Asks for the Hub URL, node id and code when not given.
    Start            Start the Node in the background (log .local/logs/remote-node.log) and wait until it is online.
    Status           Show the Node's link to the Hub, sessions and waiting mail.
    Stop             Stop the Node started by this script (by recorded PID only).
    ConfigureClaude  Write a Claude Code MCP config for one of the agents this Node may host (-Agent) and print the
                     command that starts Claude Code with it.

    Works from a fresh clone: it builds what it needs. See docs/REMOTE.md for the whole procedure.

.EXAMPLE
    scripts/demo-remote.ps1 -Action Init -HubUrl https://aex.example.com -NodeId laptop-maria
    scripts/demo-remote.ps1 -Action Start
    scripts/demo-remote.ps1 -Action ConfigureClaude -Agent demo/claude-b
#>
[CmdletBinding()]
param(
    [Parameter(Mandatory)][ValidateSet('Init', 'Start', 'Status', 'Stop', 'ConfigureClaude')]
    [string]$Action,
    [string]$HubUrl,
    [string]$NodeId,
    # Prefer leaving it out: you are then prompted without echo, so the code stays out of shell history.
    [string]$Code,
    [string]$Listen = 'http://127.0.0.1:7101',
    [string]$Workspace,
    [string]$Agent,
    [string]$Out,
    [switch]$AllowInsecureHttp,
    [switch]$Force
)

$ErrorActionPreference = 'Stop'
$Root = Resolve-Path (Join-Path $PSScriptRoot '..')
Set-Location $Root

$Local = Join-Path $Root '.local'
$RemoteDir = Join-Path $Local 'remote'
$Config = Join-Path $RemoteDir 'node.settings.json'
$State = Join-Path $RemoteDir 'state'
$Pids = Join-Path $Local 'pids'
$Logs = Join-Path $Local 'logs'
$PidFile = Join-Path $Pids 'remote-node.pid'
$Published = Join-Path $Local 'bin'
$Aex = Join-Path $Published 'aex/aex.dll'
$Bridge = Join-Path $Published 'aex-mcp/aex-mcp.dll'

function Write-Step([string]$Message) { Write-Host "==> $Message" -ForegroundColor Cyan }

function Get-NodeProcess {
    if (-not (Test-Path $PidFile)) { return $null }
    $process = Get-Process -Id ([int](Get-Content $PidFile -Raw)) -ErrorAction SilentlyContinue
    if ($null -eq $process) { Remove-Item $PidFile -Force; return $null }
    $process
}

function Invoke-Publish {
    if (Get-NodeProcess) {
        Write-Step 'The Node is running: keeping the current .local/bin/ (Stop first to pick up code changes)'
        return
    }
    if (-not (Get-Command dotnet -ErrorAction SilentlyContinue)) {
        throw 'The .NET SDK is not installed (dotnet not found). Install the .NET 10 SDK from https://dot.net and retry.'
    }
    Write-Step 'Publishing aex and aex-mcp to .local/bin/ (Release)'
    foreach ($p in @(@('src/AgentExchange.Node', 'aex'), @('src/AgentExchange.McpBridge', 'aex-mcp'))) {
        dotnet publish (Join-Path $Root $p[0]) -c Release -o (Join-Path $Published $p[1]) --nologo -v quiet | Out-Host
        if ($LASTEXITCODE -ne 0) { throw "Publishing $($p[1]) failed (see the output above)" }
    }
}

function Assert-Initialised {
    if (-not (Test-Path $Config)) { throw 'This machine is not enrolled yet: run scripts/demo-remote.ps1 -Action Init first.' }
    if (-not (Test-Path $Aex) -or -not (Test-Path $Bridge)) { Invoke-Publish }
}

function Read-Value([string]$Value, [string]$Prompt) {
    if ($Value) { return $Value }
    $answer = Read-Host $Prompt
    if (-not $answer) { throw "$Prompt is required." }
    $answer.Trim()
}

function Invoke-Init {
    $hub = Read-Value $HubUrl 'Hub URL (e.g. https://aex.example.com)'
    $node = Read-Value $NodeId 'Node id (from the operator, e.g. laptop-maria)'
    $secret = $Code
    if (-not $secret) {
        $secure = Read-Host 'Enrollment code (aexe_..., input hidden)' -AsSecureString
        $secret = [System.Net.NetworkCredential]::new('', $secure).Password
    }
    $secret = $secret.Trim()
    if (-not $secret.StartsWith('aexe_')) { throw "That is not an enrollment code (it starts with 'aexe_'). Ask the Hub operator for one: aex admin enroll." }
    if (Get-NodeProcess) { throw 'The Node is running; Stop it before re-initialising.' }

    Invoke-Publish
    New-Item -ItemType Directory -Force $RemoteDir | Out-Null
    $arguments = @('node', 'init', '--hub-url', $hub, '--node-id', $node, '--listen', $Listen, '--state', $State, '--config', $Config)
    if ($Workspace) { $arguments += @('--workspace', $Workspace) }
    if ($AllowInsecureHttp) { $arguments += '--allow-insecure-http' }
    if ($Force) { $arguments += '--force' }

    # The code travels in an environment variable for this one call only: not on a command line, not in history.
    $env:AEX_ENROLLMENT_CODE = $secret
    try { & dotnet $Aex @arguments | Out-Host; $exit = $LASTEXITCODE }
    finally { Remove-Item Env:AEX_ENROLLMENT_CODE -ErrorAction SilentlyContinue }
    if ($exit -ne 0) { throw "aex node init failed (exit $exit); see the message above and docs/REMOTE.md (troubleshooting)." }
    Write-Host ''
    Write-Host 'Next: scripts/demo-remote.ps1 -Action Start' -ForegroundColor Cyan
}

function Test-PortFree([string]$Url) {
    $uri = [Uri]$Url
    $listener = [System.Net.Sockets.TcpListener]::new([System.Net.IPAddress]::Parse($uri.Host.Trim('[', ']')), $uri.Port)
    try { $listener.Start(); $listener.Stop(); $true } catch { $false }
}

function Start-Node {
    Assert-Initialised
    if ($p = Get-NodeProcess) { Write-Host "    Node already running (pid $($p.Id))"; Show-Status; return }
    Invoke-Publish
    $listenUrl = (Get-Content $Config -Raw | ConvertFrom-Json).listenUrl
    if (-not (Test-PortFree $listenUrl)) {
        throw "The Node's local port ($listenUrl) is in use by another process. Stop that process, or re-run Init with -Listen http://127.0.0.1:<free port> -Force and a new code."
    }
    New-Item -ItemType Directory -Force $Pids, $Logs | Out-Null
    Write-Step 'Starting the Node'
    $argumentLine = ('"{0}" node run --config "{1}"' -f $Aex, $Config)
    $process = Start-Process -FilePath 'dotnet' -ArgumentList $argumentLine -PassThru -WindowStyle Hidden -WorkingDirectory $Root `
        -RedirectStandardOutput (Join-Path $Logs 'remote-node.log') -RedirectStandardError (Join-Path $Logs 'remote-node.err.log')
    Set-Content -Path $PidFile -Value $process.Id -NoNewline
    Write-Host "    started (pid $($process.Id), log .local/logs/remote-node.log)"
    for ($i = 0; $i -lt 30; $i++) {
        Start-Sleep -Seconds 1
        & dotnet $Aex node status --config $Config --json *> $null
        if ($LASTEXITCODE -eq 0) { break }
        if ($process.HasExited) { throw "The Node exited (code $($process.ExitCode)); see .local/logs/remote-node.log and remote-node.err.log." }
    }
    Show-Status
}

function Show-Status {
    Assert-Initialised
    $p = Get-NodeProcess
    Write-Host ('    process: {0}' -f $(if ($p) { "running (pid $($p.Id))" } else { 'stopped' }))
    & dotnet $Aex node status --config $Config | Out-Host
}

function Stop-Node {
    $p = Get-NodeProcess
    if ($p) { Stop-Process -Id $p.Id -Force; Write-Host "    Node stopped (pid $($p.Id))" } else { Write-Host '    Node not running' }
    Remove-Item $PidFile -ErrorAction SilentlyContinue
}

function Invoke-ConfigureClaude {
    Assert-Initialised
    if (-not $Agent) { throw 'Pass -Agent <owner/name>: one of the agents listed by Init (e.g. demo/claude-b).' }
    $target = if ($Out) { $Out } else { Join-Path $RemoteDir ('claude-{0}.mcp.json' -f ($Agent -replace '[^A-Za-z0-9._-]', '_')) }
    $arguments = @('configure', 'claude', '--config', $Config, '--agent', $Agent, '--out', $target, '--bridge', $Bridge)
    if ($Workspace) { $arguments += @('--workspace', $Workspace) }
    & dotnet $Aex @arguments | Out-Host
    if ($LASTEXITCODE -ne 0) { throw "aex configure claude failed (exit $LASTEXITCODE)" }
    Write-Host "Copy skills/agent-exchange into your project's .claude/skills/ so Claude knows the conventions (docs/REMOTE.md)."
}

switch ($Action) {
    'Init' { Invoke-Init }
    'Start' { Start-Node }
    'Status' { Show-Status }
    'Stop' { Stop-Node }
    'ConfigureClaude' { Invoke-ConfigureClaude }
}

exit 0
