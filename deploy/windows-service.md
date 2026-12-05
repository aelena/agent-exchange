# Running the Hub as a Windows service

The Hub is a plain ASP.NET Core app; any service wrapper that restarts it on failure works. Two options.

## Option 1: a self-contained exe with `sc.exe`

```powershell
dotnet publish src/AgentExchange.Hub -c Release -r win-x64 --self-contained -o C:\AgentExchange\hub
```

The Hub reads settings from the environment. For a service, put them in the service's own environment
(registry, readable only by Administrators and SYSTEM), not in a file under the repository:

```powershell
$envBlock = @(
  'ConnectionStrings__Hub=Host=127.0.0.1;Port=55432;Database=agentexchange;Username=aex;Password=<secret>',
  'AEX_ADMIN_TOKEN=<secret>',
  'ASPNETCORE_URLS=http://127.0.0.1:7000',
  'NO_COLOR=1'
)
sc.exe create AgentExchangeHub binPath= "C:\AgentExchange\hub\AgentExchange.Hub.exe" start= delayed-auto obj= "NT AUTHORITY\LocalService"
New-ItemProperty -Path HKLM:\SYSTEM\CurrentControlSet\Services\AgentExchangeHub -Name Environment -PropertyType MultiString -Value $envBlock -Force
# Restart after a crash: 5 s, 5 s, then every 30 s; reset the failure count after a day.
sc.exe failure AgentExchangeHub reset= 86400 actions= restart/5000/restart/5000/restart/30000
sc.exe failureflag AgentExchangeHub 1
sc.exe start AgentExchangeHub
```

The Hub calls `UseWindowsService()`: under the Service Control Manager it reports its state, stops gracefully on
`sc.exe stop`, uses its install folder as content root and also logs to the Windows Event Log (source
`AgentExchangeHub`). Outside a service the call does nothing. `LocalService` needs read access to
`C:\AgentExchange\hub` (the default ACL of a new folder under `C:\` grants it to Users).

## Option 2: a service wrapper (NSSM or WinSW) around `dotnet`

Useful when you want stdout logs in files and the framework-dependent build.

```powershell
dotnet publish src/AgentExchange.Hub -c Release -o C:\AgentExchange\hub
nssm install AgentExchangeHub "C:\Program Files\dotnet\dotnet.exe" "C:\AgentExchange\hub\AgentExchange.Hub.dll"
nssm set AgentExchangeHub AppDirectory C:\AgentExchange\hub
nssm set AgentExchangeHub AppEnvironmentExtra ConnectionStrings__Hub=... AEX_ADMIN_TOKEN=... ASPNETCORE_URLS=http://127.0.0.1:7000 NO_COLOR=1
nssm set AgentExchangeHub AppStdout C:\AgentExchange\logs\hub.log
nssm set AgentExchangeHub AppStderr C:\AgentExchange\logs\hub.err.log
nssm set AgentExchangeHub AppExit Default Restart
nssm start AgentExchangeHub
```

Either way: PostgreSQL must be reachable (the Compose `db` service restarts on its own with Docker Desktop's
"start on login"), `/health/ready` reports whether the database is reachable, and Nodes reconnect by
themselves after any restart (docs/OPERATIONS.md).
