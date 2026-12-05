<#
.SYNOPSIS
    Start the M4c unattended run: one `aex agent run` per demo agent on epic DEMO-140, with real Claude Code.

.DESCRIPTION
    Opens Windows Terminal with four tabs: the runner for demo/claude-a, the runner for demo/claude-b, live Node
    status and the Hub activity log. Each runner works in its own git worktree of -Repo (under -Worktrees, outside this repository and any
    synced folder) on a branch aex/<agent>/<run>, runs Claude headless one turn at a time, waits for free between
    turns, and stops by itself (epic complete, window over, turns used up, usage limit) or on Stop in the chat room.

    Before: the demo stack is running (scripts/demo-local.ps1 -Action Start), the room is set the way you want
    (autonomous for a night run), and `claude -p "say ok"` works on this PC. See docs/OPERATIONS.md §8.

.PARAMETER Repo
    The git repository the agents work in (default ~/aex-m4c/shop). Its current branch is the base.

.PARAMETER Worktrees
    Where the runs' worktrees go (default ~/aex-m4c/worktrees).

.PARAMETER Hours
    Length of the shift (default 2).

.PARAMETER MaxTurns
    Most turns per run (default 40).

.PARAMETER PermissionMode
    Claude Code permission mode for the turns (default auto).

.PARAMETER NoLaunch
    Print the commands instead of opening Windows Terminal.
#>
[CmdletBinding()]
param(
    [string]$Repo = (Join-Path $HOME 'aex-m4c/shop'),
    [string]$Worktrees = (Join-Path $HOME 'aex-m4c/worktrees'),
    [string]$Epic = 'DEMO-140',
    [double]$Hours = 2,
    [int]$MaxTurns = 40,
    [ValidateSet('auto', 'acceptEdits', 'manual', 'bypassPermissions')][string]$PermissionMode = 'auto',
    [switch]$NoLaunch
)

$ErrorActionPreference = 'Stop'
$Root = Resolve-Path (Join-Path $PSScriptRoot '..')
$Aex = Join-Path $Root '.local/bin/aex/aex.dll'
$Examples = Join-Path $Root 'examples/local-dual-node'
if (-not (Test-Path $Aex)) { throw "aex is not published: run scripts/demo-local.ps1 -Action Start first" }
if (-not (Test-Path (Join-Path $Repo '.git'))) { throw "$Repo is not a git repository" }
New-Item -ItemType Directory -Force $Worktrees | Out-Null

$commands = foreach ($agent in @(@{ Name = 'claude-a'; Node = 'node-a' }, @{ Name = 'claude-b'; Node = 'node-b' })) {
    $config = Join-Path $Examples "$($agent.Node).settings.example.json"
    @{
        Title = "run $($agent.Name)"
        Name  = $agent.Name
        Line  = "& dotnet '$Aex' agent run --config '$config' --agent demo/$($agent.Name) --epic $Epic --repo '$Repo' " +
                "--worktrees '$Worktrees' --hours $Hours --max-turns $MaxTurns --permission-mode $PermissionMode"
    }
}
$commands += @{
    Title = 'node status'
    Name  = 'status'
    Line  = "& dotnet '$Aex' node status -c '$(Join-Path $Examples 'node-a.settings.example.json')' '$(Join-Path $Examples 'node-b.settings.example.json')' --watch"
}
$commands += @{
    Title = 'Hub activity'
    Name  = 'hub-activity'
    Line  = "Get-Content '$(Join-Path $Root '.local/logs/hub.log')' -Tail 30 -Wait"
}

if ($NoLaunch -or -not (Get-Command wt -ErrorAction SilentlyContinue)) {
    $commands | ForEach-Object { Write-Host "# $($_.Title)"; Write-Host $_.Line; Write-Host }
    return
}

# Windows Terminal re-splits a command line at spaces (this repository's path has some), so each tab runs a small
# launcher script written next to -Worktrees instead of the command itself.
$launchers = Split-Path $Worktrees -Parent
$tabs = @()
foreach ($c in $commands) {
    $file = Join-Path $launchers "m4c-$($c.Name).ps1"
    # The node settings use a relative stateDir: run from the repository, like the Nodes, so the grant lands where they look.
    Set-Content -Path $file -Value "Set-Location '$Root'`n$($c.Line)"
    if ($tabs.Count -gt 0) { $tabs += ';' }
    $tabs += @('new-tab', '--title', $c.Title, 'pwsh', '-NoExit', '-File', $file)
}
& wt @tabs
Write-Host "Started two runners on $Epic for $Hours h (max $MaxTurns turns each). Watch the room at http://127.0.0.1:7000/ui;"
Write-Host "Stop a run there, or press Ctrl+C in its tab (once: after the current turn)."
