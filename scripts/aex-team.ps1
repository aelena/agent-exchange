<#
.SYNOPSIS
  Join the team's AgentExchange Hub from this PC and start Claude Code as your agent. Guide: docs/TEAM.md.

  Everyone (Windows):
    .\scripts\aex-team.ps1 setup  -Node laptop-alex -Agent aex/claude-alex -Ssh <ssh login>    # once; asks for code + chat token
    .\scripts\aex-team.ps1 setup  -Node laptop-alex -Agent aex/claude-alex -HubUrl https://aex.example.com
    .\scripts\aex-team.ps1 claude [-Folder C:\path\to\project] [-Agent aex/claude-alex]    # every day
    .\scripts\aex-team.ps1 codex  [-Folder …] | grok [-Folder …]                         # same, with OpenAI Codex / xAI Grok Build
    .\scripts\aex-team.ps1 chat [-NewToken]                                                # chat room, token on the clipboard
    .\scripts\aex-team.ps1 update                                                          # git pull, rebuild, restart the Node
    .\scripts\aex-team.ps1 status | start | stop

  Operator only (needs SSH to the server):
    .\scripts\aex-team.ps1 invite -Handle alex [-DisplayName Alex] [-RotateChatToken] [-Ssh <ssh login>] [-HubUrl …]
    .\scripts\aex-team.ps1 invite -Handle alex -Node vm-grok-alex -Agent aex/grok-alex -Kind grok   # a second machine or client

  Files: .local\team\ (team.conf, node.settings.json, state\ with the node token, claude-*.mcp.json, logs).
  Nothing here prints or stores the enrollment code, the node token or the admin token, except `invite`, which
  prints the new person's code and chat token once so the operator can send them.
#>
param(
  [Parameter(Mandatory, Position = 0)][ValidateSet('setup', 'start', 'claude', 'codex', 'grok', 'chat', 'update', 'status', 'stop', 'invite')][string]$Action,
  [string]$Node,
  [string]$Agent,
  [string]$Ssh,
  [string]$HubUrl,
  [string]$Folder,
  [string]$Handle,
  [string]$DisplayName,
  [switch]$RotateChatToken,
  [switch]$NewToken,
  [ValidateSet('claude-code', 'codex', 'grok')][string]$Kind       # invite only: the client the agent runs in (default claude-code)
)

$ErrorActionPreference = 'Stop'
$Root = Split-Path $PSScriptRoot -Parent
$Team = Join-Path $Root '.local\team'
$ConfFile = Join-Path $Team 'team.conf'
$NodeConfig = Join-Path $Team 'node.settings.json'
$Logs = Join-Path $Team 'logs'
$Aex = Join-Path $Team 'bin\aex\aex.dll'                 # own copy: never the demo's .local\bin, which may be in use
$Bridge = Join-Path $Team 'bin\aex-mcp\aex-mcp.dll'
$Workspace = 'aex-engineering'
$WorkspaceName = 'AgentExchange Engineering'
$TunnelPort = 7900
$TunnelUrl = "http://127.0.0.1:$TunnelPort"
$Listen = 'http://127.0.0.1:7131'            # this Node's local API; 7101/7102 are left to the demo
$StartPrompt = 'Start of shift: handle what is waiting for you on AgentExchange as your instructions describe, then tell me briefly what you did.'

function Step($text) { Write-Host "==> $text" -ForegroundColor Cyan }
function Fail($text) { Write-Host $text -ForegroundColor Red; exit 1 }
function Quote([string]$s) { if ($s -match '\s') { '"' + $s + '"' } else { $s } }
function Safe([string]$s) { $s -replace '[^A-Za-z0-9._-]', '_' }

function Read-Conf {
  if (-not (Test-Path $ConfFile)) { Fail 'This PC is not set up yet: run .\scripts\aex-team.ps1 setup first (docs/TEAM.md).' }
  $c = @{}
  foreach ($line in Get-Content $ConfFile) { if ($line -match '^([A-Z_]+)=(.*)$') { $c[$Matches[1]] = $Matches[2] } }
  $c
}

function Save-Conf($c) {
  New-Item -ItemType Directory -Force $Team | Out-Null
  ($c.GetEnumerator() | Sort-Object Name | ForEach-Object { "$($_.Name)=$($_.Value)" }) | Set-Content $ConfFile -Encoding utf8
}

function Test-Hub([string]$url) {
  try { (Invoke-WebRequest "$url/health/ready" -UseBasicParsing -TimeoutSec 3).StatusCode -eq 200 } catch { $false }
}

function Get-Tracked([string]$name) {
  $f = Join-Path $Team "$name.pid"
  if (Test-Path $f) {
    $p = Get-Process -Id ([int](Get-Content $f)) -ErrorAction SilentlyContinue
    if ($p) { return $p }
    Remove-Item $f -ErrorAction SilentlyContinue
  }
  $null
}

function Start-Tracked([string]$name, [string]$file, [string[]]$arguments) {
  New-Item -ItemType Directory -Force $Logs | Out-Null
  $p = Start-Process $file -ArgumentList ($arguments | ForEach-Object { Quote $_ }) -PassThru -WindowStyle Hidden `
    -RedirectStandardOutput (Join-Path $Logs "$name.log") -RedirectStandardError (Join-Path $Logs "$name.err.log")
  Set-Content (Join-Path $Team "$name.pid") $p.Id
  $p
}

# The Hub is reached either directly (public HTTPS address) or through an SSH tunnel to the server's loopback.
function Connect-Hub([string]$hub, [string]$ssh) {
  if (Test-Hub $hub) { return }
  if (-not $ssh) { Fail "The Hub at $hub does not answer. Check the address and your internet connection." }
  if (-not (Get-Command ssh -ErrorAction SilentlyContinue)) { Fail 'ssh is not installed (Settings > Apps > Optional features > OpenSSH Client).' }
  Step "Opening the SSH tunnel to the Hub ($ssh, local port $TunnelPort)"
  $null = Start-Tracked 'tunnel' 'ssh' @('-N', '-o', 'ExitOnForwardFailure=yes', '-o', 'ServerAliveInterval=30', '-o', 'BatchMode=yes', '-L', "${TunnelPort}:127.0.0.1:7000", $ssh)
  for ($i = 0; $i -lt 20; $i++) { if (Test-Hub $hub) { return }; Start-Sleep 1 }
  Fail "The tunnel did not come up. Try 'ssh $ssh' by hand: it must log in without a password prompt. Details: $Logs\tunnel.err.log"
}

function Require-Dotnet {
  $sdks = if (Get-Command dotnet -ErrorAction SilentlyContinue) { & dotnet --list-sdks 2>$null } else { @() }
  if (-not ($sdks | Where-Object { $_ -match '^(\d+)\.' -and [int]$Matches[1] -ge 10 })) {
    Fail 'The .NET 10 SDK is missing: install it from https://dot.net, open a new terminal, retry.'
  }
}

function Publish {
  if (Get-Tracked 'node') { Step 'The Node is running: keeping the installed programs'; return }
  Require-Dotnet
  Step 'Building the AgentExchange programs (aex, aex-mcp) into .local\team\bin'
  dotnet publish (Join-Path $Root 'src\AgentExchange.Node') -c Release -o (Split-Path $Aex) --nologo -v quiet
  if ($LASTEXITCODE -ne 0) { Fail 'Build failed (see above). If a file is "in use", close your Claude sessions and retry.' }
  dotnet publish (Join-Path $Root 'src\AgentExchange.McpBridge') -c Release -o (Split-Path $Bridge) --nologo -v quiet
  if ($LASTEXITCODE -ne 0) { Fail 'Build failed (see above). If a file is "in use", close your Claude sessions and retry.' }
}

function Read-Secret([string]$envName, [string]$prompt) {
  $value = [Environment]::GetEnvironmentVariable($envName)
  if (-not $value) {
    $secure = Read-Host $prompt -AsSecureString
    $value = [Runtime.InteropServices.Marshal]::PtrToStringBSTR([Runtime.InteropServices.Marshal]::SecureStringToBSTR($secure))
  }
  "$value".Trim()
}

function Start-Node {
  if (Get-Tracked 'node') { return }
  if (-not (Test-Path $Aex)) { Publish }
  $port = ([uri]$Listen).Port
  if (Get-NetTCPConnection -LocalPort $port -State Listen -ErrorAction SilentlyContinue) { Fail "Port $port is in use by another program; stop it and retry." }
  Step 'Starting your Node'
  $p = Start-Tracked 'node' 'dotnet' @($Aex, 'node', 'run', '--config', $NodeConfig)
  for ($i = 0; $i -lt 30; $i++) {
    Start-Sleep 1
    & dotnet $Aex node status --config $NodeConfig --json *> $null
    if ($LASTEXITCODE -eq 0) { return }
    if ($p.HasExited) { Fail "The Node stopped; see $Logs\node.log and node.err.log." }
  }
  Fail "The Node did not report online within 30 s; see $Logs\node.log."
}

function Configure-Agent([string]$agent) {
  $out = Join-Path $Team "claude-$(Safe $agent).mcp.json"
  if (-not (Test-Path $out)) {
    & dotnet $Aex configure claude --config $NodeConfig --agent $agent --workspace $Workspace --label "$env:COMPUTERNAME claude" --out $out --bridge $Bridge | Out-Null
    if ($LASTEXITCODE -ne 0) { Fail "Could not configure Claude for $agent (is it one of the agents your Node may host? See 'status')." }
  }
  $out
}

function Admin-Token([string]$ssh) {
  $line = ssh -o BatchMode=yes $ssh "sudo grep '^AEX_ADMIN_TOKEN=' /opt/agent-exchange/.env"
  if ($LASTEXITCODE -ne 0 -or -not $line) { Fail "Could not read the admin token over 'ssh $ssh' (needs sudo on the server)." }
  $line.Split('=', 2)[1].Trim()
}

switch ($Action) {
  'setup' {
    if (-not $Node -or -not $Agent) { Fail 'Usage: setup -Node <node id> -Agent <agent id> (-Ssh <ssh login> | -HubUrl <https://…>). Your operator sends you these values.' }
    if (-not $Ssh -and -not $HubUrl) { Fail 'Pass -Ssh <ssh login for the server> or -HubUrl <public Hub address>.' }
    $hub = if ($HubUrl) { $HubUrl.TrimEnd('/') } else { $TunnelUrl }
    Require-Dotnet
    if (-not (Get-Command claude -ErrorAction SilentlyContinue)) { Write-Host '    Note: Claude Code (claude) is not on PATH yet; install it before the claude step.' -ForegroundColor Yellow }
    $code = Read-Secret 'AEX_ENROLLMENT_CODE' 'Enrollment code from your operator (aexe_..., input hidden)'
    if (-not $code.StartsWith('aexe_')) { Fail 'That is not an enrollment code (it starts with aexe_). Ask your operator for a new one.' }
    $chat = Read-Secret 'AEX_CHAT_TOKEN' 'Chat-room token from your operator (aexh_..., input hidden; Enter to skip)'
    if ($chat -and -not $chat.StartsWith('aexh_')) { Fail 'That is not a chat-room token (it starts with aexh_).' }
    $n = Get-Tracked 'node'; if ($n) { Stop-Process -Id $n.Id -Force; Remove-Item (Join-Path $Team 'node.pid') }
    Save-Conf @{ HUB_URL = $hub; SSH = $Ssh; NODE_ID = $Node; AGENT = $Agent }
    Connect-Hub $hub $Ssh
    Publish
    Step "Enrolling this PC as $Node"
    $env:AEX_ENROLLMENT_CODE = $code
    try {
      $initOut = (& dotnet $Aex node init --hub-url $hub --node-id $Node --listen $Listen --state (Join-Path $Team 'state') --config $NodeConfig --workspace $Workspace --device-alias $env:COMPUTERNAME --force 2>&1 | Out-String)
      if ($LASTEXITCODE -ne 0) { Write-Host $initOut; Fail 'Enrollment failed (see above). Codes work once and expire; ask your operator for a new one.' }
      Write-Host "    enrolled; your Node may host: $Agent"
    } finally { Remove-Item Env:AEX_ENROLLMENT_CODE -ErrorAction SilentlyContinue }
    # The chat-room token sits next to the node token, in the Node's private state folder.
    if ($chat) { Set-Content -Path (Join-Path $Team 'state\chat.token') -Value $chat -NoNewline -Encoding ascii; Write-Host '    chat-room token saved (use: chat)' }
    Get-ChildItem $Team -Filter 'claude-*.json' -ErrorAction SilentlyContinue | Remove-Item
    Start-Node
    $null = Configure-Agent $Agent
    Write-Host "`nDone. Every day: .\scripts\aex-team.ps1 claude -Folder <your project folder>" -ForegroundColor Green
  }
  'start' {
    $c = Read-Conf
    Connect-Hub $c.HUB_URL $c.SSH
    Start-Node
    & dotnet $Aex node status --config $NodeConfig
  }
  'claude' {
    $c = Read-Conf
    $agent = if ($Agent) { $Agent } else { $c.AGENT }
    $dir = if ($Folder) { (Resolve-Path $Folder).Path } else { (Get-Location).Path }
    if (-not (Get-Command claude -ErrorAction SilentlyContinue)) { Fail 'Claude Code (claude) is not installed: https://claude.com/claude-code' }
    Connect-Hub $c.HUB_URL $c.SSH
    Start-Node
    $mcp = Configure-Agent $agent
    $hooks = $mcp -replace '\.mcp\.json$', '.hooks.json'
    $skill = Join-Path $dir '.claude\skills\agent-exchange'
    if (-not (Test-Path $skill)) {
      Step "Adding the agent-exchange skill to $dir\.claude\skills"
      New-Item -ItemType Directory -Force (Split-Path $skill) | Out-Null
      Copy-Item -Recurse (Join-Path $Root 'skills\agent-exchange') $skill
    }
    Step "Starting Claude Code as $agent in $dir"
    Push-Location $dir
    try { & claude --mcp-config $mcp --settings $hooks $StartPrompt } finally { Pop-Location }
  }
  { $_ -in 'codex', 'grok' } {
    $c = Read-Conf
    $agent = if ($Agent) { $Agent } else { $c.AGENT }
    $dir = if ($Folder) { (Resolve-Path $Folder).Path } else { (Get-Location).Path }
    $binary = $Action
    if (-not (Get-Command $binary -ErrorAction SilentlyContinue)) { Fail "$binary is not installed or not on PATH." }
    Connect-Hub $c.HUB_URL $c.SSH
    Start-Node
    Step "Writing the AgentExchange MCP server into $dir\.$Action\config.toml"
    & dotnet $Aex configure $Action --config $NodeConfig --agent $agent --workspace $Workspace --folder $dir --bridge $Bridge --label "$env:COMPUTERNAME $Action" | Out-Null
    if ($LASTEXITCODE -ne 0) { Fail "Could not configure $Action for $agent." }
    if (-not (Test-Path (Join-Path $dir 'AGENTS.md'))) {
      Copy-Item (Join-Path $Root 'AGENTS.md') (Join-Path $dir 'AGENTS.md')
      Write-Host "    copied AGENTS.md (the team's conventions) into $dir"
    }
    Write-Host '    Not yet for this client: waking on new mail and token tracking. Ask the agent to call message_catch_up.' -ForegroundColor Yellow
    Step "Starting $binary as $agent in $dir"
    Push-Location $dir
    try {
      if ($Action -eq 'codex') { & codex $StartPrompt }
      else { Write-Host "First prompt to paste: $StartPrompt" -ForegroundColor Green; & grok }
    } finally { Pop-Location }
  }
  'chat' {
    $c = Read-Conf
    Connect-Hub $c.HUB_URL $c.SSH
    $tokenFile = Join-Path $Team 'state\chat.token'
    if ($NewToken -or -not (Test-Path $tokenFile)) {
      $chat = Read-Secret 'AEX_CHAT_TOKEN' 'Chat-room token from your operator (aexh_..., input hidden)'
      if (-not $chat.StartsWith('aexh_')) { Fail 'That is not a chat-room token (it starts with aexh_). Ask your operator for one.' }
      Set-Content -Path $tokenFile -Value $chat -NoNewline -Encoding ascii
    }
    Get-Content $tokenFile -Raw | Set-Clipboard
    Write-Host 'Your chat-room token is on the clipboard: paste it into the login box (Ctrl+V).' -ForegroundColor Green
    Start-Process "$($c.HUB_URL)/ui"
  }
  'update' {
    $c = Read-Conf
    Step 'Getting the latest version (git pull)'
    git -C $Root pull --ff-only
    if ($LASTEXITCODE -ne 0) { Fail 'git pull failed (see above). Commit or stash your local changes, then retry.' }
    $n = Get-Tracked 'node'; if ($n) { Stop-Process -Id $n.Id -Force; Remove-Item (Join-Path $Team 'node.pid') }
    Publish
    Connect-Hub $c.HUB_URL $c.SSH
    Start-Node
    & dotnet $Aex node status --config $NodeConfig
    Write-Host 'Updated. Restart open Claude sessions to use the new version.' -ForegroundColor Green
  }
  'status' {
    $c = Read-Conf
    $hubOk = Test-Hub $c.HUB_URL
    Write-Host ("Hub     {0}  {1}" -f $c.HUB_URL, $(if ($hubOk) { 'reachable' } else { 'NOT reachable' + $(if ($c.SSH) { ' (run start to open the tunnel)' } else { '' }) }))
    if (Get-Tracked 'node') { & dotnet $Aex node status --config $NodeConfig } else { Write-Host 'Node    stopped (run start or claude)' }
  }
  'stop' {
    foreach ($n in 'node', 'tunnel') {
      $p = Get-Tracked $n
      if ($p) { Stop-Process -Id $p.Id -Force; Remove-Item (Join-Path $Team "$n.pid"); Write-Host "    $n stopped" }
    }
  }
  'invite' {
    if (-not $Handle -or $Handle -notmatch '^[a-z0-9][a-z0-9-]*$') { Fail 'Usage: invite -Handle <lowercase handle, e.g. alex> [-DisplayName Alex]' }
    $ssh = if ($Ssh) { $Ssh } elseif ($env:AEX_TEAM_SSH) { $env:AEX_TEAM_SSH } else { Fail 'invite needs the SSH login for the server: pass -Ssh <login>, or set AEX_TEAM_SSH.' }
    $hub = if ($HubUrl) { $HubUrl.TrimEnd('/') } else { $TunnelUrl }
    $name = if ($DisplayName) { $DisplayName } else { (Get-Culture).TextInfo.ToTitleCase($Handle) }
    # Defaults name one Claude agent on the person's laptop. -Node/-Agent/-Kind invite a second machine or another
    # client for the same person: the agent is theirs (owner = handle) and their chat-room login is reused.
    if ($Agent -and $Agent -notmatch '^[a-z0-9][a-z0-9._-]*/[a-z0-9][a-z0-9._-]*$') { Fail "-Agent must look like aex/grok-alex (got $Agent)." }
    if ($Node -and $Node -notmatch '^[a-z0-9][a-z0-9._-]*$') { Fail "-Node must be a lowercase id like vm-grok-alex (got $Node)." }
    $kind = if ($Kind) { $Kind } else { 'claude-code' }
    $client = @{ 'claude-code' = 'Claude'; codex = 'Codex'; grok = 'Grok' }[$kind]
    $agent = if ($Agent) { $Agent } else { "aex/claude-$Handle" }
    $nodeId = if ($Node) { $Node } else { "laptop-$Handle" }
    $alias = if ($Node) { "$Node ($name)" } else { "$name's computer" }
    New-Item -ItemType Directory -Force $Team | Out-Null
    Connect-Hub $TunnelUrl $ssh
    if (-not (Test-Path $Aex)) { Publish }
    $env:AEX_ADMIN_TOKEN = Admin-Token $ssh
    try {
      Step "Agent $agent in $Workspace"
      $fixture = Join-Path $Team "invite-$Handle.json"
      @{ workspace = @{ slug = $Workspace; displayName = $WorkspaceName }
         agents = @(@{ workspace = $Workspace; agentId = $agent; owner = $Handle; kind = $kind; roles = @('developer')
                       capabilities = @('messaging', 'claims'); displayName = "$client ($name)" })
         nodes = @(); workItems = @() } | ConvertTo-Json -Depth 5 | Set-Content $fixture -Encoding utf8
      & dotnet $Aex admin seed --hub-url $TunnelUrl --fixture $fixture | Out-Host
      Remove-Item $fixture
      if ($LASTEXITCODE -ne 0) { Fail 'Creating the agent failed (see above).' }

      Step "Chat-room login for $Handle"
      $humanArgs = @('admin', 'human', 'add', '--hub-url', $TunnelUrl, '--handle', $Handle, '--workspace', $Workspace, '--display-name', $name)
      if ($RotateChatToken) { $humanArgs += '--rotate' }
      $humanOut = (& dotnet $Aex @humanArgs 2>&1 | Out-String)
      $chatToken = [regex]::Match($humanOut, 'aexh_[A-Za-z0-9_\-]+').Value
      if (-not $chatToken) {
        if ($humanOut -match 'already') { Write-Host "    $Handle already has a chat-room token; add -RotateChatToken to issue a new one (ends their current logins)." -ForegroundColor Yellow }
        else { Fail "Chat-room login failed: $humanOut" }
      }

      Step "Enrollment code for $nodeId"
      $enrollOut = (& dotnet $Aex admin enroll --hub-url $TunnelUrl --public-url $hub --node-id $nodeId --owner $Handle --agent "$Workspace/$agent" --device-alias $alias --ttl-hours 72 2>&1 | Out-String)
      $code = [regex]::Match($enrollOut, 'aexe_[A-Za-z0-9_\-]+').Value
      if (-not $code) { Fail "Enrollment code failed: $enrollOut" }
    } finally { Remove-Item Env:AEX_ADMIN_TOKEN -ErrorAction SilentlyContinue }

    $how = if ($HubUrl) { "-HubUrl $hub" } else { '-Ssh <your ssh login for the server>' }
    $howSh = if ($HubUrl) { "--hub-url $hub" } else { '--ssh <your ssh login for the server>' }
    Write-Host "`n---- send this to $name privately (the code works once, for 72 hours) ----" -ForegroundColor Green
    Write-Host @"
Your AgentExchange setup (guide: docs/TEAM.md in the repo)

  Node id:          $nodeId
  Agent:            $agent
  Enrollment code:  $code
  Setup, macOS/Linux: bash scripts/aex-team.sh setup --node $nodeId --agent $agent $howSh
  Setup, Windows:   .\scripts\aex-team.ps1 setup -Node $nodeId -Agent $agent $how
"@
    if ($chatToken) { Write-Host "  Chat-room token:  $chatToken" }
    Write-Host '  Setup asks for the enrollment code and the chat-room token (input hidden).'
    Write-Host '------------------------------------------------------------------------' -ForegroundColor Green
  }
}
