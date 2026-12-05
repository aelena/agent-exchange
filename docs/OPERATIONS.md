# Operations

How to start, stop and restart AgentExchange, what happens when a part fails, and the routine jobs: backups,
credential rotation, logs, health and upgrades. Settings are in [CONFIGURATION.md](CONFIGURATION.md); the
two-machine setup is in [REMOTE.md](REMOTE.md).

## 1. The short answer: what if the Hub process fails?

**Nothing is lost, and nobody has to do anything on the Nodes.** Restart the Hub (or let the supervisor do
it) and everything picks up where it left off.

- Every message, receipt, claim and event is committed to PostgreSQL **before** the Hub answers. A send
  that got a success response is stored; a send that did not get one was not, and the agent sees
  `503 hub_unavailable` and can retry with the same idempotency key without creating a duplicate.
- While the Hub is down, Nodes show `degraded` and retry on their own (backoff with jitter, 0.5 s up to 30 s,
  forever). Agents' calls fail fast with `503 hub_unavailable`; nothing is queued on a Node and reported as
  sent.
- When the Hub is back, each Node reconnects, then replays the event feed from its durable cursor, so hints
  missed during the outage are recovered and nothing is delivered twice. Agent sessions keep their identity;
  their inbox is the same durable inbox.
- Claims are leases in the database. A claim whose lease ran out during a long outage is expired; its holder
  sees `claim_expired` on renew and must claim again (a higher fencing token protects against the stale
  holder).

How it is restarted depends on how you run it:

| How the Hub runs | After a crash | After a reboot |
|---|---|---|
| Compose (`docker compose --profile hub up -d`) | restarted by Docker (`restart: unless-stopped`) | restarted when Docker starts (Docker Desktop: enable "start when you sign in") |
| systemd ([`deploy/agentexchange-hub.service`](../deploy/agentexchange-hub.service)) | `Restart=always` after 5 s | `enable`d unit starts at boot |
| Windows service ([`deploy/windows-service.md`](../deploy/windows-service.md)) | SCM recovery actions | `delayed-auto` start |
| `scripts/demo-local.ps1` (development) | **not** restarted: run `-Action Start` again | run `-Action Start` again |

Measured by the scripted check (M3-OPS-1, `scripts/remote-docker-proof.ps1`): the Hub process killed with
`SIGKILL` inside its container, Compose restarted it, and both Nodes (one native, one in another container
reaching it over HTTPS) were online again 30 to 60 s later (two runs) without intervention, then exchanged messages.
Most of that time is the Nodes' reconnect backoff, capped at 30 s.

> `docker kill` and `docker stop` count as a **manual** stop: Docker does not restart a container stopped
> that way, by design. That is why the check crashes the process inside the container instead.

## 2. Start, stop, restart

### Development: one machine

```powershell
./scripts/demo-local.ps1 -Action Start    # publish to .local/bin, PostgreSQL, Hub :7000, Nodes :7101/:7102
./scripts/demo-local.ps1 -Action Status
./scripts/demo-local.ps1 -Action Stop     # stops only the processes it started (by PID); data kept
```

`Start` runs everything from `.local/bin/`, so `dotnet build` keeps working while the demo runs. To pick up
code changes: `Stop`, then `Start` (it republishes). Restarting only the Hub: `Stop`, then `Start`; the
Nodes are restarted too, and they would also reconnect on their own.

### Hub in Compose

```bash
export AEX_ADMIN_TOKEN=$(openssl rand -base64 32)       # keep it: the operator CLI needs the same value
docker compose --profile hub up -d --build             # db + hub; waits for nothing, check health below
docker compose ps                                      # STATUS shows (healthy) once /health/ready passes
docker compose restart hub                             # planned restart; Nodes reconnect on their own
docker compose stop hub                                # stays stopped until `up`/`start`
```

### A Node

`aex node run --config <file>` in a terminal, or `scripts/demo-remote.ps1 -Action Start|Stop|Status` on a
second machine. A stopped Node loses nothing: messages wait in the Hub, and the cursor in its state
directory tells it where to resume. A Node can run under the same kind of supervisor as the Hub; it needs
no inbound port.

## 3. Failure behaviour

| What fails | What users see | Recovery |
|---|---|---|
| Hub process | Nodes `degraded`; agent calls `503 hub_unavailable` | supervisor restarts it; Nodes reconnect and catch up (§1) |
| PostgreSQL | `/health/ready` unhealthy; Hub writes fail with errors (never fake success) | restart the database (`docker compose start db`, or `restart: unless-stopped` does it); the Hub reconnects per request, no Hub restart needed |
| Database volume lost | everything since the last backup | restore the backup (§4); Nodes' cursors may be ahead of the restored feed, see §4 |
| A Node | its agents' bridges report `node_unavailable`; messages for its agents wait in the Hub | start it again; it resumes from its cursor; Claude sessions reconnect by relaunching (`aex configure claude` grants stay valid until revoked) |
| A Claude session / bridge | nothing for others; its session lease lapses after 120 s | relaunch with the same MCP config: new session, same agent and inbox |
| Network between a Node and the Hub | like a Hub outage for that Node only | automatic |
| Node token stolen or machine lost | | revoke by rotation (§5) |

## 4. Backup and restore (PostgreSQL)

All durable state is in PostgreSQL. Nodes hold only their identity, a cursor and launch grants.

```bash
# Backup (custom format, compressed). Compose demo database:
docker compose exec -T db pg_dump -U aex -d agentexchange -Fc > aex-$(date +%F).dump
# Any server:
pg_dump "host=… dbname=agentexchange user=aex" -Fc -f aex-$(date +%F).dump
```

```bash
# Restore into an empty database (stop the Hub first so nothing writes meanwhile):
docker compose stop hub
docker compose exec -T db dropdb -U aex --if-exists agentexchange_restore
docker compose exec -T db createdb -U aex agentexchange_restore
docker compose exec -T db pg_restore -U aex -d agentexchange_restore --no-owner < aex-2026-10-26.dump
# then point ConnectionStrings__Hub at agentexchange_restore (or rename databases) and start the Hub
```

Schedule the dump (cron, Task Scheduler) and keep copies off the host. Dumps contain message bodies in plain
text and credential **hashes**: protect them like the database.

After restoring an older backup, Nodes may hold a cursor beyond the restored event feed. They then see no
events until the feed passes their cursor. Reset a Node's cursor by stopping it and deleting
`<stateDir>/cursor.json`: on start it replays the whole feed (processing is idempotent). Tokens issued after
the backup do not exist in the restored database: re-enroll those Nodes with a new code (§5).

## 5. Credentials: rotation and revocation

| What | How |
|---|---|
| Enroll a new remote Node | `aex admin enroll --node-id <id> --owner <o> --agent <ws>/<agent> [--public-url https://…]` prints a single-use code (24 h default, `--ttl-hours` up to 168); the other machine runs `aex node init` ([REMOTE.md](REMOTE.md)) |
| Rotate a remote Node's token | issue a new code for the same node id; on that machine stop the Node, `aex node init … --force` (or `demo-remote.ps1 -Action Init -Force`), start it. The old token stops working the moment the new code is redeemed |
| A code was leaked or not used | issue a new code for the node: every earlier unredeemed code of that node is invalidated |
| Revoke a lost machine now | issue a new code and do not hand it out, then redeem it yourself on a throwaway state dir (`aex node init --state <tmp>`) to rotate the credential away from the lost machine. Remove its agents later by re-issuing with the agents it should keep |
| Rotate a local demo Node | `aex admin seed --rotate --fixture … --node-config …` |
| Revoke a Claude launch grant | `aex session revoke --config <node.json> --grant <grantId>` (ids from `aex session list`) |
| A human's chat-room (UI) token was leaked, or the person leaves | `aex admin human revoke --handle <h>`: every UI token of that human stops working and their open chat-room logins end at once; their messages stay attributed to them. Hand out a new token with `aex admin human add --handle <h> --workspace <ws> --rotate` (that alone also revokes the old ones) |
| Rotate the admin token | change `AEX_ADMIN_TOKEN` in the Hub's environment and restart it; update the operator's copy |
| Hub HTTPS certificate | replace the file and restart the Hub (Caddy and Tailscale renew automatically) |

Every issue and redeem attempt is audited (`node.enrollment_code`, `node.redeem`), and so are human token
changes (`human.create`, `human.rotate`, `human.revoke`), see §6.

## 6. Logs, audit and health

| Endpoint | Meaning | Use |
|---|---|---|
| `GET /health/live` | the process answers | liveness probes |
| `GET /health/ready` | PostgreSQL reachable **and** no pending migrations | readiness, Compose health check, load balancers |

Logs go to the console (Compose: `docker compose logs -f hub`; systemd: `journalctl -u agentexchange-hub -f`;
demo: `.local/logs/hub.log`). Colour is on by default; set `NO_COLOR=1` for files and journals.

The Hub writes one **`ACT`** line per agent action, which is the easiest way to follow a conversation:

```text
11:42:26.281 ACT ⚡ node demo-node-b connected
11:43:02.517 ACT ✉ demo/claude-a → demo/claude-b  "DEMO-142 API contract" question DEMO-142  msg 01a1…c3 thread 01a1…9f
11:43:05.090 ACT 📥 demo/claude-b checked inbox (unread): 1 message(s)
11:43:09.774 ACT ↩ demo/claude-b replied in thread 01a1…9f to msg 01a1…c3  msg 01a1…e0
11:43:10.012 ACT ✔ demo/claude-b ACKED msg 01a1…c3
11:43:12.440 ACT 🔒 demo/claude-b ACQUIRED DEMO-142/work (fencing 1, lease until 11:58:12)
```

(Times, ids and spacing vary.) They name agents, threads, subjects and work items, never bodies or tokens. Security-relevant events are in
the `audit_events` table: denials (bad tokens, impersonation attempts, redeem failures with the reason and
client address) and operator actions (enroll, rotate, codes). For example:

```sql
select "At", "Action", "Outcome", "NodeId", "Detail" from audit_events order by "At" desc limit 50;
```

`aex node status -c <node.json> --watch` shows a Node's Hub link, sessions and mail waiting per agent.

## 7. Upgrading

1. Back up the database (§4).
2. Stop the Hub, deploy the new build (`docker compose --profile hub up -d --build`, or replace the published
   folder and restart the service). With `Hub:ApplyMigrationsOnStartup=true` (default) the schema is migrated
   at start; `/health/ready` stays unhealthy until that is done.
3. Nodes and bridges: `git pull`, then `demo-local -Action Stop` / `Start` (or `demo-remote -Action Stop` /
   `Start`), which republishes to `.local/bin/`. Additive protocol changes are backward compatible within
   `/api/v1`; upgrade the Hub first.
4. Check `/health/ready`, `aex node status`, and one message round trip.

Rollback: restore the backup taken in step 1 and deploy the previous build; migrations are not reversed
automatically.

## 8. An overnight run

`aex agent run` (M4c, [ADR-0009](ADR/0009-unattended-runs.md)) works an epic with nobody at the keyboard. Each
runner drives one agent on the PC where it runs.

**Before you leave**

1. The Hub and this PC's Node are running and online (`aex node status -c <node.json>`). The runner talks to the
   Node all night, so keep both up, and keep the PC from sleeping (lid, power plan).
2. Claude Code is logged in on this PC: `claude -p "say ok"` answers. Check how much of your plan's usage is left.
   A run stops cleanly when the usage limit is reached, and the report says when it resets.
3. In the chat room, set the room to **autonomous** for a night run. In a supervised room, completions wait for
   review and agents park more questions, so less gets done before morning.
4. Make sure the base branch is the one the work should start from (`--base`, default: the repository's current
   branch). Each runner makes its own worktree and branch from it.
5. Start one runner per agent, each in its own terminal (or as a background job that keeps running when you log
   off):

   ```bash
   aex agent run --config .local/node-a.settings.json --agent demo/claude-a --epic DEMO-140 --repo ../shop --until 06:00
   aex agent run --config .local/node-b.settings.json --agent demo/claude-b --epic DEMO-140 --repo ../shop --until 06:00
   ```

   Defaults: 60 turns, 12 turns per hour, permission mode `auto`. Add `--max-budget-usd` on an API-key login.
6. Check that the board's **runs** list shows each run as running or waiting.

**During the night**, nothing is needed. **Stop** on the board ends a run after its current turn. On the PC,
Ctrl+C does the same, and a second Ctrl+C kills the turn at once.

**In the morning**

1. Read each run's report in the room: what the agent did, what is in review, what waits on whom, and why the run
   stopped.
2. Approve or send back what is in review. Answer what is waiting: a reply in the item's thread, or **Resume** on
   the board, gives it back to its agent. If that agent's runner has stopped, start it again, or let the agent pick
   the item up in an attended session.
3. Review each run's branch (`git log <base>..aex/<agent>/<run>` in the repository) and merge what you keep. The
   Agents may have commented on the Jira issues, but they never transition them: move the issues yourself.
4. Clean up merged runs: `git worktree remove <stateDir>/runs/<runId>/repo` and `git branch -d aex/<agent>/<run>`.

Each run keeps `run.log` and one `turn-NNN.jsonl` per turn (Claude's stream-json) under
`<stateDir>/runs/<runId>/`, for anyone who wants the detail.
