<#
.SYNOPSIS
    Prepare and launch the M2 smoke test: two real Claude Code sessions, each bound to its own Node.

.DESCRIPTION
    1. Starts the one-machine stack (scripts/demo-local.ps1 -Action Start).
    2. Generates a secret-free MCP config per agent with `aex configure claude` (fresh launch grants).
    3. Creates two separate working folders OUTSIDE the repository (default ~/aex-m2/claude-a|b), each with
       the agent-exchange skill under .claude/skills/ and a PROMPTS.md to copy from.
    4. Opens Windows Terminal with four tabs: Claude A, Claude B, live Node status (aex node status --watch) and the
       Hub activity log (colored ACT lines for sends, replies, reads, acks, claims).

    The folders live outside the repo on purpose: inside it, Claude would load this project's own context and
    hooks, which would contaminate the test. See docs/DEMO.md §4 for the procedure.

.PARAMETER WaitMinutes
    How long an idle Claude keeps listening for new mail after each turn (aex configure claude --wait-minutes;
    default 10, 0 = never wakes on its own). Raise it for an epic run, where a teammate can be idle for longer
    than one item takes, e.g. -WaitMinutes 60.

.PARAMETER PermissionMode
    Claude Code permission mode for both agents (claude --permission-mode). Default auto: the working folders are
    throwaway sandboxes, and the agents run commands nobody can list in advance (node --test, pytest, ...), so
    per-command prompts would stall an unattended run. acceptEdits or manual bring the prompts back.
    The AgentExchange tools are pre-approved in every mode (aex configure claude).
    Both agents also start with --setting-sources project,local: your user-level settings and hooks (for example a
    break reminder or a notes hook) stay out of the test. User-level skills and CLAUDE.md still load.

.PARAMETER Fresh
    Start the agents with no leftovers from an earlier run: deletes both working folders (claude-a|b under
    -WorkRoot, including whatever the agents wrote there) and Claude Code's auto-memory for those folders
    (<claude config dir>/projects/<folder>/memory). Session transcripts are kept. Close the old Claude tabs first.
    Each working folder is its own git repository (created here), because Claude Code keys auto-memory by git
    root: without it, a folder inside another repository (a home folder under git, say) would share, and write
    to, that repository's memory.
    Pair it with demo-local.ps1 -Action Reset -Force, which wipes the Hub side.
#>
[CmdletBinding()]
param(
    [string]$WorkRoot = (Join-Path $HOME 'aex-m2'),
    [ValidateRange(0, 240)][int]$WaitMinutes = 10,
    [switch]$Fresh,
    [ValidateSet('auto', 'acceptEdits', 'manual')][string]$PermissionMode = 'auto',
    [switch]$NoLaunch
)

$ErrorActionPreference = 'Stop'
$Root = Resolve-Path (Join-Path $PSScriptRoot '..')
Set-Location $Root
# demo-local.ps1 Start publishes aex and aex-mcp here; MCP configs point at this copy, so rebuilding the
# solution while Claude sessions run never touches the files they execute.
$Aex = Join-Path $Root '.local/bin/aex/aex.dll'
$Bridge = Join-Path $Root '.local/bin/aex-mcp/aex-mcp.dll'
$Examples = Join-Path $Root 'examples/local-dual-node'

& (Join-Path $PSScriptRoot 'demo-local.ps1') -Action Start | Out-Null
if (-not (Test-Path $Bridge)) { throw "aex-mcp was not published to $Bridge; run scripts/demo-local.ps1 -Action Stop, then Start again" }
foreach ($name in 'node-a', 'node-b') {
    & dotnet $Aex node status --config (Join-Path $Examples "$name.settings.example.json") | Select-Object -First 1 | Out-Host
    if ($LASTEXITCODE -ne 0) { throw "$name is not online; see .local/logs/$name.log" }
}

$agents = @(
    @{ Key = 'a'; Agent = 'demo/claude-a'; Node = 'node-a'; Peer = 'demo/claude-b' },
    @{ Key = 'b'; Agent = 'demo/claude-b'; Node = 'node-b'; Peer = 'demo/claude-a' }
)

# Claude Code keeps per-repository state under <config dir>/projects/<git root path, every non-alphanumeric as '-'>;
# each working folder gets its own repository below, so that is the folder itself.
$ClaudeProjects = Join-Path ($env:CLAUDE_CONFIG_DIR ?? (Join-Path $HOME '.claude')) 'projects'

foreach ($a in $agents) {
    $dir = Join-Path $WorkRoot "claude-$($a.Key)"
    if ($Fresh) {
        $memory = Join-Path $ClaudeProjects ((([System.IO.Path]::GetFullPath($dir)) -replace '[^A-Za-z0-9]', '-')) 'memory'
        foreach ($path in $dir, $memory) {
            if (Test-Path $path) {
                Remove-Item -Recurse -Force $path
                Write-Host "  fresh: deleted $path" -ForegroundColor Yellow
            }
        }
    }
    $mcp = Join-Path $Root ".local/claude-$($a.Key).mcp.json"
    New-Item -ItemType Directory -Force (Join-Path $dir '.claude/skills') | Out-Null
    if (-not (Test-Path (Join-Path $dir '.git'))) {
        & git init -q $dir
        if ($LASTEXITCODE -ne 0) { throw "git init failed in $dir" }
    }
    Copy-Item -Recurse -Force (Join-Path $Root 'skills/agent-exchange') (Join-Path $dir '.claude/skills/')

    & dotnet $Aex configure claude --config (Join-Path $Examples "$($a.Node).settings.example.json") --agent $a.Agent --out $mcp --bridge $Bridge --wait-minutes $WaitMinutes | Out-Null
    if ($LASTEXITCODE -ne 0) { throw "aex configure claude failed for $($a.Agent)" }
    $a.Dir = $dir
    $a.Mcp = $mcp
    $a.Hooks = $mcp -replace '\.mcp\.json$', '.hooks.json'
}

Set-Content -Path (Join-Path $agents[0].Dir 'PROMPTS.md') -Value @'
# Claude A (demo/claude-a on demo-node-a)

The tab starts with a start-of-shift prompt: Claude already knows who it is and what is waiting (server instructions).

1. Ask demo/claude-b about work item DEMO-142 with the subject "DEMO-142 API contract": will the similarity-search endpoint return scores normalised to 0..1? Include a proposed response shape.

2. (after Claude B replied) Check for claude-b's reply and tell me what was agreed and what is still open.

3. (after you exited Claude B) Ask demo/claude-b, subject "DEMO-142 pagination": opaque cursor or page numbers?
'@

Set-Content -Path (Join-Path $agents[1].Dir 'PROMPTS.md') -Value @'
# Claude B (demo/claude-b on demo-node-b)

The tab starts with a start-of-shift prompt: Claude handles whatever is waiting (the digest in its server instructions) without being told.

1. If Claude A's question arrived after this session started: "check your inbox and answer claude-a".

2. Exit with /exit. After Claude A sent the pagination question, relaunch in this tab (the Up arrow does not work here):
   see .local/m2-relaunch.txt in the repo for the exact command (it includes the start prompt).
   Expected: without being asked, Claude B handles the pending pagination question.
'@

$monitorArgs = @($Aex, 'node', 'status', '--config', "$Examples/node-a.settings.example.json", "$Examples/node-b.settings.example.json", '--watch', '2')

Write-Host ''
Write-Host 'M2 ready:' -ForegroundColor Cyan
foreach ($a in $agents) {
    Write-Host "  Claude $($a.Key.ToUpper()): $($a.Dir)"
    Write-Host "    cd `"$($a.Dir)`"; claude --mcp-config `"$($a.Mcp)`" --strict-mcp-config --setting-sources 'project,local' --permission-mode $PermissionMode --settings `"$($a.Hooks)`" `"Start of shift: handle what is waiting for you on AgentExchange as your instructions describe, then tell me briefly what you did.`""
}
Set-Content -Path (Join-Path $Root '.local/m2-relaunch.txt') -Value ($agents | ForEach-Object { "Claude $($_.Key.ToUpper()):  cd `"$($_.Dir)`"; claude --mcp-config `"$($_.Mcp)`" --strict-mcp-config --setting-sources 'project,local' --permission-mode $PermissionMode --settings `"$($_.Hooks)`" `"Start of shift: handle what is waiting for you on AgentExchange as your instructions describe, then tell me briefly what you did.`"" })

if ($NoLaunch) { return }

# The start prompt makes each agent handle what is waiting for it as soon as it starts (see aex configure claude).
$startPrompt = 'Start of shift: handle what is waiting for you on AgentExchange as your instructions describe, then tell me briefly what you did.'
# --settings loads the AgentExchange hooks (aex configure claude writes them next to the MCP config): live
# "new mail" notes, keep working while new items wait, and wake an idle Claude when mail arrives (ADR-0006).
$launchA = "claude --mcp-config '$($agents[0].Mcp)' --strict-mcp-config --setting-sources 'project,local' --permission-mode $PermissionMode --settings '$($agents[0].Hooks)' '$startPrompt'"
$launchB = "claude --mcp-config '$($agents[1].Mcp)' --strict-mcp-config --setting-sources 'project,local' --permission-mode $PermissionMode --settings '$($agents[1].Hooks)' '$startPrompt'"
$wtArgs = @(
    '-w', 'new',
    'new-tab', '--title', 'Claude A (node-a)', '-d', $agents[0].Dir, 'pwsh', '-NoExit', '-Command', $launchA, ';',
    'new-tab', '--title', 'Claude B (node-b)', '-d', $agents[1].Dir, 'pwsh', '-NoExit', '-Command', $launchB, ';',
    'new-tab', '--title', 'Node status', '-d', $Root, 'dotnet') + $monitorArgs + @(
    ';', 'new-tab', '--title', 'Hub activity', '-d', $Root, 'pwsh', '-NoExit', '-Command', "Get-Content '$Root/.local/logs/hub.log' -Tail 30 -Wait"
)
# Start-Process does not quote array elements; paths here may contain spaces.
$argumentLine = ($wtArgs | ForEach-Object { if ($_ -match '\s') { '"' + ($_ -replace '"', '\"') + '"' } else { $_ } }) -join ' '
Start-Process wt -ArgumentList $argumentLine
Write-Host 'Opened Windows Terminal: tabs "Claude A (node-a)", "Claude B (node-b)", "Node status", "Hub activity".' -ForegroundColor Cyan
