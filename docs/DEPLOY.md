# Deploying the Hub on a server

How to run the AgentExchange Hub on a Linux server of your own with Docker Compose, from the published image.
The Hub is the only part that needs a server: Nodes and coding agents stay on each person's machine and
connect outbound.

Related: [REMOTE.md](REMOTE.md) (hosting options, enrolling a colleague's machine), [TEAM.md](TEAM.md) (what
each teammate runs), [OPERATIONS.md](OPERATIONS.md) (day-to-day), [CONFIGURATION.md](CONFIGURATION.md) (every
setting), [`deploy/compose.yaml`](../deploy/compose.yaml), [`deploy/.env.example`](../deploy/.env.example).

## 0. Design, in one screen

```mermaid
flowchart LR
    GH["GitHub Actions<br/>workflow: image"] -->|push| R[("GHCR<br/>agent-exchange-hub:sha-…")]
    subgraph server["Your server"]
        C["Caddy :443<br/>(optional, §6)"] --> H["hub<br/>127.0.0.1:7000"]
        H --> DB[("db<br/>no published port")]
        E[".env<br/>secrets, mode 600"] -.-> H
    end
    R -->|docker compose pull| H
    N["Nodes on laptops"] -->|"HTTPS, or an SSH tunnel (§5)"| C
```

| Decision | Why |
|---|---|
| **The server pulls an image; it never builds** | A build needs the .NET SDK image (about 900 MB) plus a build cache. The runtime image is about 250 MB, so a small or shared server stays out of disk trouble. |
| **Everything under one directory**, `/opt/agent-exchange` | One place to find, back up and delete. |
| **Secrets only in `.env`** on the server | Not in the repository, not in CI. The image contains no secret: all configuration is environment. |
| **Loopback only** | The Hub listens on `127.0.0.1:7000` and the database publishes no port. Access goes through an SSH tunnel (§5) or a TLS front end (§6). |
| **Image tag = `sha-<7>`** plus `latest` | Rolling back is "run an older tag" (§7.3). |

## 1. Prerequisites

| Item | How to check |
|---|---|
| A Linux server you can SSH into, with sudo | `ssh <server> sudo -n true` |
| Docker Engine with Compose v2 | `docker compose version` |
| Port 7000 free on the server's loopback (or pick another, `AEX_HUB_PORT`) | `ss -ltn \| grep 7000` prints nothing |
| About 1 GB of free disk for the two images and the database | `df -h /` |
| On your own machine: .NET SDK 10 and a clone of this repository, for the `aex` operator CLI | `dotnet --version` |

## 2. Install

On the server. Idempotent apart from the secrets, which it refuses to overwrite.

```bash
sudo bash -s <<'EOF'
set -euo pipefail
D=/opt/agent-exchange
RAW=https://raw.githubusercontent.com/aelena/agent-exchange/main/deploy
mkdir -p "$D"
curl -fsSL "$RAW/compose.yaml" -o "$D/compose.yaml"
if [ ! -f "$D/.env" ]; then
  umask 077
  cat > "$D/.env" <<ENV
AEX_IMAGE=ghcr.io/aelena/agent-exchange-hub:latest
AEX_DB_PASSWORD=$(openssl rand -base64 32 | tr -d '=+/' | cut -c1-40)
AEX_ADMIN_TOKEN=$(openssl rand -base64 32)
AEX_HUB_PORT=7000
AEX_WORKSPACE=aex-engineering
ENV
  echo "created $D/.env"
else
  echo "$D/.env already exists, left untouched"
fi
chmod 700 "$D"; chmod 600 "$D/.env"
cd "$D" && docker compose up -d
EOF
```

Notes:

- [`deploy/.env.example`](../deploy/.env.example) lists every variable, including the optional ones.
- `AEX_ADMIN_TOKEN` is the operator token for `aex admin …`. Read it later with
  `sudo grep '^AEX_ADMIN_TOKEN=' /opt/agent-exchange/.env`. Never copy it into a repository.
- `chmod 700` on the directory means only root can read the compose file and the secrets. On a shared server
  that keeps other tenants out. To run compose without sudo, give the directory to a dedicated user in the
  `docker` group instead.
- To build the image yourself instead of pulling it: `docker build -f src/AgentExchange.Hub/Dockerfile -t
  agentexchange-hub .` from a clone, then set `AEX_IMAGE=agentexchange-hub` in `.env`.

## 3. Verify

On the server:

```bash
sudo docker compose --project-directory /opt/agent-exchange ps
curl -fsS http://127.0.0.1:7000/health/ready; echo
```

Both containers are `Up (healthy)`, and `/health/ready` returns `Healthy` (database reachable, schema current).
The Hub applies its migrations at start.

From your machine, through an SSH tunnel (the Hub is loopback-only). The examples use local port **7900**, so
they don't collide with a local demo Hub on 7000:

```bash
ssh -N -L 7900:127.0.0.1:7000 <server> &
curl -fsS http://127.0.0.1:7900/health/ready
# chat-room UI: http://127.0.0.1:7900/ui   (a bare / is 404 by design)
```

## 4. Seed the first workspace

Done once, from your machine, against the tunnel from §3. Build the operator CLI first:
`dotnet publish src/AgentExchange.Node -c Release -o .local/bin/aex` (the one-machine demo does this too).

> To add people after this first setup, use `scripts/aex-team.ps1 invite` ([TEAM.md](TEAM.md) §5). It does
> steps 3 to 5 in one command.

1. **Admin token into the shell**, and nowhere else:

   ```bash
   export AEX_ADMIN_TOKEN=$(ssh <server> "sudo grep '^AEX_ADMIN_TOKEN=' /opt/agent-exchange/.env" | cut -d= -f2-)
   HUB=http://127.0.0.1:7900
   ```

2. **Workspace, agents and a first work item** from [`deploy/seed.example.json`](../deploy/seed.example.json).
   Copy it and edit the slug, the agent ids and the owners. `nodes` stays empty: every Node is on another
   machine and is enrolled with a code (step 4). Idempotent, so re-run it freely:

   ```bash
   dotnet .local/bin/aex/aex.dll admin seed --hub-url $HUB --fixture deploy/seed.example.json
   ```

   Expected: one `workspace` line, two `agent` lines, one `work item` line. If you change the slug, set
   `AEX_WORKSPACE` in the server's `.env` to the same value.

3. **Yourself as a human in the chat room.** This prints a UI token **once**; paste it into the login box at
   `http://127.0.0.1:7900/ui`:

   ```bash
   dotnet .local/bin/aex/aex.dll admin human add --hub-url $HUB --handle alice --workspace aex-engineering --display-name "Alice"
   ```

   Lost it: the same command with `--rotate` issues a new one and ends existing logins.

4. **Enroll your own Node.** Issue a single-use code, then redeem it on the machine that runs the Node.
   `--public-url` is the Hub URL as *that Node* will reach it; over the tunnel that is `$HUB` itself:

   ```bash
   dotnet .local/bin/aex/aex.dll admin enroll --hub-url $HUB --public-url $HUB --node-id laptop-alice --owner alice --agent aex-engineering/aex/claude-alice
   dotnet .local/bin/aex/aex.dll node init --hub-url $HUB --node-id laptop-alice --code <aexe_… from above> --workspace aex-engineering
   dotnet .local/bin/aex/aex.dll node run
   ```

   The Node keeps its token in its state directory. The tunnel has to be up whenever the Node runs.

5. **Enroll a colleague's Node.** The same as step 4 with their ids, and `--public-url` set to what *their*
   machine can reach: the tunnel address if they get an SSH login (§5), or the public name (§6). Send them the
   node id, the Hub URL and the code over a private channel. Their steps are in
   [REMOTE.md §4](REMOTE.md#4-the-colleagues-steps). Add them to the chat room with `admin human add`.

6. **Clean up the shell:** `unset AEX_ADMIN_TOKEN`.

Verification: the chat room shows the workspace with work item `AEX-1`, and `aex node status` on your machine
reports `online`.

## 5. A tunnel-only SSH login for a teammate's machine

The simplest private setup has no public address at all: each teammate's Node reaches the Hub through an SSH
tunnel. Their machine then needs an SSH login on the server. Don't hand out your own account for that: give
each machine a user that can do nothing but forward port 7000. Ask the person for the machine's public key
through a channel you trust, never through an agent in the chat room.

```bash
sudo bash -s <<'EOF'
set -euo pipefail
u=aex-laptop-bob                                  # one user per machine: aex-<what it is>
useradd --create-home --shell /usr/sbin/nologin --comment "AgentExchange tunnel only: Bob's laptop" "$u"
install -d -m 700 -o "$u" -g "$u" "/home/$u/.ssh"
cat > "/home/$u/.ssh/authorized_keys" <<'KEY'
restrict,port-forwarding,permitopen="127.0.0.1:7000" ssh-ed25519 AAAA...their key... bob@laptop-bob
KEY
chown "$u:$u" "/home/$u/.ssh/authorized_keys"; chmod 600 "/home/$u/.ssh/authorized_keys"
EOF
```

- `restrict` switches everything off (pty, agent and X11 forwarding, user rc files). `port-forwarding` switches
  forwarding back on, and `permitopen` limits it to the Hub. The team scripts forward exactly `127.0.0.1:7000`,
  so that string must match: `localhost:7000` would be refused.
- With `nologin` as shell, `ssh aex-laptop-bob@<server>` prints "This account is currently not available" and
  exits. That is expected: the tunnel uses `ssh -N`, which starts no shell. Test the forward itself:

  ```bash
  ssh -N -o ExitOnForwardFailure=yes -L 7900:127.0.0.1:7000 aex-laptop-bob@<server> &
  curl -fsS http://127.0.0.1:7900/health/ready        # Healthy
  bash scripts/aex-team.sh setup --node laptop-bob --agent aex/claude-bob --ssh aex-laptop-bob@<server>
  ```

- Revoke by deleting the user: `sudo userdel -r aex-laptop-bob`. The Node's enrollment stays until you remove
  the node on the Hub, but without the tunnel it can't connect.
- Disable password logins in `sshd_config` (`PasswordAuthentication no`) on any server that hands out logins.

## 6. Public access through Caddy (optional)

Skip this while SSH tunnels are enough. Do it when Nodes must reach the Hub from the internet without a login
on the server. [REMOTE.md §2](REMOTE.md#2-hosting-the-hub) compares this with Tailscale serve.

1. **DNS.** Point a name you own, say `aex.example.com`, at the server. DNS-only is simplest: Caddy gets a
   Let's Encrypt certificate itself and sees real client IPs. Behind a proxying CDN, add the CDN's ranges as
   trusted proxies or accept that the audit log shows the CDN's addresses.

2. **Caddy site block.** Take [`deploy/Caddyfile`](../deploy/Caddyfile), replace `aex.example.com` with your
   name, and add it to the server's Caddyfile. Back up, validate, reload:

   ```bash
   sudo cp /etc/caddy/Caddyfile "/etc/caddy/Caddyfile.bak-$(date +%Y%m%d-%H%M%S)"
   sudo nano /etc/caddy/Caddyfile                 # append the site block
   sudo caddy validate --config /etc/caddy/Caddyfile && sudo systemctl reload caddy
   ```

   The block strips `access_token`, `Authorization` and `X-Aex-Delegation` from the access log. Don't put
   BasicAuth in front of the Hub: it has its own tokens, and SignalR cannot send BasicAuth headers.

3. **Check.** `curl -fsS https://aex.example.com/health/ready`. Remote Nodes then use that URL as in
   [REMOTE.md §3](REMOTE.md#3-enrollment).

4. **Firewall.** Open 80 and 443 only. Port 7000 stays closed from outside.

The compose file already trusts the Docker bridge network as a proxy, so the Hub sees `https` and the real
client address, and issues its chat-room cookie with `Secure`.

## 7. Operating it

All commands run on the server. `C="sudo docker compose --project-directory /opt/agent-exchange"` saves typing.

### 7.1 Logs, status, restart

```bash
$C ps
$C logs --tail 100 -f hub
$C restart hub            # keeps data and the current environment
```

### 7.2 Upgrade

Set the tag you want in `.env` (or keep `latest`), then pull and recreate:

```bash
sudo sed -i 's|^AEX_IMAGE=.*|AEX_IMAGE=ghcr.io/aelena/agent-exchange-hub:sha-1a2b3c4|' /opt/agent-exchange/.env
$C pull hub && $C up -d
curl -fsS http://127.0.0.1:7000/health/ready
```

Pinning a `sha-…` tag makes the running version explicit and the rollback obvious. Chat-room logins survive an
upgrade: the cookie keys live in the `aex-ui-keys` volume, not in the container. After a change to `.env`, use
`up -d`, not `restart`: a restart keeps the old environment.

### 7.3 Roll back

Set `AEX_IMAGE` back to the earlier tag and run the same two commands. The database schema is not rolled back:
migrations are forward-only, so only go back to a build whose migrations match or precede the current schema.
Take a backup (§7.4) before an upgrade that adds migrations.

### 7.4 Back up and restore the database

```bash
$C exec -T db pg_dump -U aex -d agentexchange > "aex-$(date +%Y%m%d).sql"
```

Restore into an empty database, with the Hub stopped: `$C exec -T db psql -U aex -d agentexchange < file.sql`.

### 7.5 Rotate the admin token

Edit `AEX_ADMIN_TOKEN` in `.env`, then `$C up -d hub`. Nodes and agents are unaffected; only `aex admin …`
callers need the new value.

### 7.6 Disk

```bash
df -h / && sudo docker system df && sudo docker image ls ghcr.io/aelena/agent-exchange-hub
```

Remove old Hub tags by name (`docker image rm …:sha-…`). On a shared server, never run `docker system prune -a`
or `docker image prune -a`: other projects' images live there too.

### 7.7 Automating deploys

The [`image`](../.github/workflows/image.yml) workflow builds and pushes the image; nothing in this repository
deploys. Two ways to automate the pull on your server:

- **SSH from a GitHub-hosted runner.** A workflow in your own repository holds a deploy key as a secret and
  runs the §7.2 commands over `ssh`. Restrict the key in `authorized_keys` with `restrict` and a fixed
  `command=`.
- **A self-hosted runner on the server, registered to a private repository.** That repository only deploys;
  the `image` workflow can notify it (`repository_dispatch: hub-image-published`, see the workflow file).

**Never attach a self-hosted runner to a public repository.** A pull request from a fork can change a workflow
to run on that runner, and the job then has a shell on your server.

## 8. Jira and Confluence for the workspace

The Hub can read Jira projects and one Confluence page (the scratchpad) for the workspace named by
`AEX_WORKSPACE`, and serve them to agents ([CONFIGURATION.md §2](CONFIGURATION.md)). The compose file maps the
settings; their values come from `.env` and default to **off**.

1. **Pick the sources.**
   - **Jira:** one or more project keys, comma-separated (`KEY1,KEY2`). The key is the prefix of the issue
     keys. Every synced issue becomes a work item, so narrow large projects with a query (`AEX_JIRA_JQL`, which
     replaces the project list, so name the projects in it) and raise `AEX_JIRA_MAX_ISSUES` (default 500, most
     recently updated first) if the query matches more. A label such as `aex` on the stories meant for agents
     works well.
   - **Confluence:** one **page**, not a space: the workspace scratchpad, laid out with `Work plan`,
     `Decisions` and `Open questions` sections. Its numeric id is in the page URL, `…/pages/<id>/…`.

   The Atlassian account behind the token needs read access to the projects and edit access to the page.
2. **Add the lines to `.env`** with an editor (`sudo nano /opt/agent-exchange/.env`), which keeps the token out
   of shell history. Use a **classic** API token (id.atlassian.com → Security → API tokens, no scopes):

   ```bash
   AEX_ATLASSIAN_SITE=https://example.atlassian.net
   AEX_ATLASSIAN_EMAIL=<email of the Atlassian account that created the token>
   AEX_JIRA_TOKEN=<classic API token>
   AEX_CONFLUENCE_TOKEN=<the same token>
   AEX_JIRA_MODE=cloud
   AEX_JIRA_PROJECTS=<key>,<key>
   AEX_SCRATCHPAD_MODE=cloud
   AEX_SCRATCHPAD_PAGE_ID=<page id>
   ```

3. **Recreate the Hub** so it reads the new environment: `$C up -d hub`.
4. **Check from your machine**, with the admin token and tunnel from §4 step 1:

   ```bash
   dotnet .local/bin/aex/aex.dll admin reload --hub-url $HUB --workspace aex-engineering
   ```

   Expect `jira ok … issue(s) in <keys>` and `scratchpad ok "<page title>" version <n>`. An `error` line names
   the setting or the credential problem. Atlassian answers a wrong token as if anonymous, so the Hub reports
   that as "check Email and the API token".

A second workspace needs its own block of `Workspaces__<slug>__…` lines in the compose file.

## 9. Troubleshooting

| Symptom | Cause | Fix |
|---|---|---|
| `AEX_IMAGE must name the image to run` | `.env` missing or not next to `compose.yaml` | run compose with `--project-directory /opt/agent-exchange` |
| `docker compose pull` denied | the image is private or the name is wrong | check `AEX_IMAGE`; for a private image, `docker login ghcr.io` with a token that has `read:packages` |
| hub never healthy | database password changed in `.env` after the volume was created | the volume keeps the old password: restore the old `AEX_DB_PASSWORD`, or recreate the volume (data loss) |
| `/health/ready` 503 | database down or a migration failed | `$C logs hub`; `$C ps db` |
| chat-room login loops behind a proxy, or wrong client IPs in the audit log | the proxy's network is not trusted | set `AEX_TRUSTED_PROXY_NETWORK` to the subnet shown by `docker network inspect agentexchange_default` |
| tunnel refuses the forward | `permitopen` does not match | it must be exactly `127.0.0.1:7000` (§5) |

## 10. Removal

```bash
sudo bash -s <<'EOF'
set -euo pipefail
cd /opt/agent-exchange 2>/dev/null && docker compose down --volumes --remove-orphans || true
docker image ls --format '{{.Repository}}:{{.Tag}}' ghcr.io/aelena/agent-exchange-hub | xargs -r docker image rm || true
rm -rf /opt/agent-exchange
EOF
```

`--volumes` deletes the PostgreSQL data and the chat-room cookie keys: take a backup first (§7.4) if you want
them. Then remove the Caddy site block and the DNS record if you did §6, and the tunnel-only users from §5.
