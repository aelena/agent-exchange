# The chat room on an iPhone or iPad

The chat room is a web page served by the Hub. This guide makes it reachable from a phone or tablet and installs it
there as an app: an icon on the home screen, full screen, with the iOS keyboard's dictation for posting. Nothing new
is exposed to the internet: the phone joins the same private network the server is on.

**Status:** guide written 2026-11-03, before the work. §1 and §2 are what to install (server once, then each
device). §3 is what changes in the chat room itself to make it installable and readable; that work is listed, not
done. Decisions taken so far are in §5.

Related: [TEAM.md](TEAM.md) (the laptop setup this adds to), [DEPLOY.md](DEPLOY.md) (the server),
[REMOTE.md §2](REMOTE.md#2-hosting-the-hub) (the hosting options this chooses from), [SECURITY.md](SECURITY.md).

## 0. How it fits together

```text
  iPhone / iPad                      Tailscale network (private)                 server <server>
  ┌──────────────────┐                                                   ┌──────────────────────────────┐
  │ Tailscale app    │──encrypted──▶ tailscaled ── tailscale serve ──▶  127.0.0.1:7000  Hub (container) │
  │ Safari / the app │   https://<server>.<tailnet>.ts.net/ui          │  Caddy on :80/:443 untouched  │
  └──────────────────┘   (TLS certificate issued by Tailscale)           │  ufw untouched (22/tcp only)  │
                                                                         └──────────────────────────────┘
```

- Today the Hub listens on the server's loopback only, and a laptop reaches it through an SSH tunnel
  ([TEAM.md, the SSH tunnel](TEAM.md#the-ssh-tunnel)). A phone can't keep an SSH tunnel open, so it needs another
  private path.
- **Tailscale** gives each device a private address on a network only your devices are on, and `tailscale serve`
  publishes the Hub on that network **with a real HTTPS certificate**. HTTPS is required anyway: Safari only
  installs a web app, and only runs its offline shell, from an `https://` page.
- The public Caddy on the host keeps serving its other sites. `tailscale serve` answers on the server's Tailscale
  address only, inside `tailscaled`, so it doesn't take port 443 from Caddy. Verify this on the day (§1.4).
- The Hub already trusts `X-Forwarded-Proto` from the Docker network (`deploy/compose.yaml`), so the login
  cookie is marked `Secure` when it comes through the proxy. No Hub setting changes.
- This is option **A** of [REMOTE.md §2](REMOTE.md#2-hosting-the-hub), chosen on 2026-11-03 over Caddy with a public
  DNS name: nobody outside the team needs the room, and nothing becomes public.

## 1. Server part (operator, once, about 15 minutes)

You need sudo on the host and a Tailscale account. Tailscale's Personal plan (free, $0) allows up to 6 users, 50 tagged resources and 1,000 ephemeral minutes,
which covers you, Alex and every phone, tablet and laptop between you. The server is a plain machine, not a tagged resource, and nothing here uses ephemeral nodes, so those two limits are irrelevant. Sign in with the identity you want the tailnet to
belong to (Google, Microsoft, GitHub or Apple); everyone who joins later signs in with their own account and is
invited to this tailnet.

### 1.1 Install Tailscale on the host (Ubuntu 24.04)

```bash
ssh <server-login>
curl -fsSL https://tailscale.com/install.sh | sh        # adds Tailscale's apt repository and installs tailscaled
sudo tailscale up                                        # prints a login URL; open it in a browser, approve the machine
tailscale status                                         # shows <server> with a 100.x.y.z address
```

Read the install script before piping it to `sh` if the host's rules ask for that; the manual steps are the apt
repository at `pkgs.tailscale.com/stable/ubuntu/noble` and `apt install tailscale`.

### 1.2 Tailnet settings (admin console, once)

In https://login.tailscale.com/admin → **DNS**:

- **MagicDNS**: on. The server becomes `<server>.<tailnet>.ts.net`, where `<tailnet>` is the name shown at the
  top of the DNS page (something like `tail1234.ts.net`).
- **HTTPS Certificates**: enable. `tailscale serve` needs it to get a certificate for that name.

In **Machines** → `<server>` → **…** → **Disable key expiry**. Otherwise the server must be re-authenticated
every 180 days and the room goes dark without warning.

### 1.3 Publish the Hub on the tailnet

```bash
sudo tailscale serve --bg http://127.0.0.1:7000      # HTTPS on :443 of the Tailscale address → the Hub
tailscale serve status                                # must list https://<server>.<tailnet>.ts.net → http://127.0.0.1:7000
```

`--bg` keeps it after you log out and across reboots. This is **serve** (tailnet only), not **funnel** (public
internet). Never run `tailscale funnel` for the Hub.

### 1.4 Verify from a laptop on the tailnet

Install Tailscale on your laptop too (§2 has the device steps; the desktop app is the same idea), then:

```bash
curl -sI https://<server>.<tailnet>.ts.net/ui | head -3      # HTTP/2 200, text/html
curl -sI https://<server>.<tailnet>.ts.net/ | head -1        # 404 is correct: only /ui is a page
ssh <server-login> "sudo ss -ltnp | grep ':443 '"                     # still only caddy: tailscale serve took no host port
```

Log in at `https://<server>.<tailnet>.ts.net/ui` with your chat-room token. If the page loads but the login
doesn't stick, see §4.

### 1.5 Letting Alex in

Tailscale → **Users** → **Invite**. He signs in with his own account, accepts, installs the app on his devices,
and uses the same address. His chat-room token is the one `invite -Handle alex` printed; he doesn't need the
SSH login for the phone.

## 2. Phone and iPad part (each person, about 5 minutes per device)

The steps are the same on iPhone and iPad. Do them in **Safari**: it is the only browser on iOS that installs a
web app with its own icon.

1. **Install Tailscale** from the App Store (free). Open it, **Log in** with the account that is on the tailnet
   (your own, or the one you were invited with), and allow it to add a **VPN configuration** when iOS asks.
   The toggle at the top turns green: *Connected*. The app's machine list shows `<server>`.
   - It stays connected in the background. If you ever turn it off, the room shows *offline* until you turn it on
     again; the app is otherwise unchanged.
   - Tailscale only routes traffic to your other Tailscale devices. Normal internet use is untouched.
2. **Open the room in Safari:** `https://<server>.<tailnet>.ts.net/ui`. The padlock must show; if Safari warns
   about the certificate, HTTPS certificates are not enabled on the tailnet (§1.2).
3. **Log in** with your chat-room token (`aexh_…`). Getting it onto the phone without reading it aloud:
   - **Mac + iPhone/iPad with the same Apple ID:** run `scripts/aex-team.sh chat` on the Mac, which copies the
     token to the clipboard; Universal Clipboard lets you paste it on the phone within a minute or so.
   - **Windows laptop:** `.\scripts\aex-team.ps1 chat` copies it; paste it into your password manager (1Password,
     Bitwarden, iCloud Keychain through a note), and copy it from there on the phone.
   - Don't paste it into a chat or an email. Rotating it ends every login made with it ([TEAM.md §5](TEAM.md#5-for-the-operator)).
4. **Add to Home Screen:** Share button (the square with the arrow) → **Add to Home Screen** → **Add**. On iPad
   the Share button is at the top right of Safari. The icon says *aex*.
5. **Open it from the icon** from now on. It runs full screen without Safari's bars, keeps your login, and gets
   the live updates like the laptop version.

The login lasts 12 hours after the last use today (sliding), the same as on the laptop. §5 proposes a longer one
for installed devices.

### 2.1 Dictating a message

Tap the message box, then the **microphone** on the iOS keyboard (bottom row, or next to the space bar), speak, and
tap **Done**. Saying "new line" inserts a line break; saying "send" types the word *send*. Then tap **Send**.
Dictation is the keyboard's own feature and works in the installed app exactly as in Safari. If there is no
microphone key: Settings → General → Keyboard → **Enable Dictation**.

Today, the Return key on the keyboard sends the message (Shift+Return for a line break, as on the laptop). On a
phone the Return key is easy to hit by accident. §5 proposes to make Return insert a line break on touch devices
and leave sending to the button.

## 3. What changes in the chat room (the work, not done yet)

The room is one page (`src/AgentExchange.Hub/Ui/index.html`, `room.css`, `room.js`), embedded in the Hub and
served with a strict Content Security Policy. Making it an installable, readable touch app means:

**Installable (PWA)**

- A web app manifest (`manifest.webmanifest`: name *aex*, `start_url` `/ui`, `display: standalone`, theme and
  background colours for both colour schemes) and icons (180 px Apple touch icon, 192 and 512 px PNG, maskable).
- `<link rel="manifest">`, `<link rel="apple-touch-icon">`, `apple-mobile-web-app-capable`, status-bar style and
  `viewport-fit=cover` in the page head, so the app uses the whole screen including the notch area.
- A small service worker (`sw.js`) that caches the shell (page, CSS, JS, icons) and serves it when the tailnet is
  off, showing *offline* instead of Safari's error page. It never caches API responses: messages come live.
- Serving the new files: `UiAssets` only knows `index.html`, `room.css` and `room.js`; the manifest, the worker and
  the icons get content types, and the `.csproj` embeds `*.webmanifest`, `*.png` and `*.svg` too.
- CSP: `default-src 'none'` blocks the manifest today; add `manifest-src 'self'` and `worker-src 'self'`.
- iOS: no web push without a later step; iOS 16.4+ supports it for installed web apps, so mention notifications
  for @mentions are a possible follow-up, not part of this.

**Usable on a phone**

- The composer sticks to the bottom above the keyboard, with `env(safe-area-inset-bottom)` padding, and the log
  scrolls under it. The Send button is a real button, at least 44 px high.
- Inputs use a 16 px font: with anything smaller, iOS zooms the page on focus and it stays zoomed.
- The board (people, epics, pending approvals, runs, tokens) is a second view reachable from the top bar, not a
  40 vh strip above the log as the ≤ 760 px layout does today. Reactions and the thread view already work with
  taps (`@media (hover: none)` shows the picker).
- Tap targets of 44 px for the message actions (reply, react, open thread) and the Approve / Reject / Resume / Stop
  buttons.

**Readable**

- Base font 16 px on touch devices (the desktop is a 12–13 px terminal look), line height 1.45, and the
  12 px "dim" metadata raised to 13–14 px with more contrast, in both colour schemes.
- An **A− / A+** control in the top bar that scales the whole page (CSS variable, saved in `localStorage`), so
  the phone and the iPad can be set differently without a setting on the Hub.
- iPad keeps the two-pane layout (log and board side by side) in landscape; in portrait (768–834 px wide) it
  uses the same layout as today at a larger size, which already fits.

**Server**: nothing besides §1. **Protocol**: nothing. **Tests**: the UI files are static, so a test that the new
paths are served with the right content type and CSP, and `node --check` on `sw.js` and `room.js`.

## 4. When something goes wrong

| Symptom | Check |
|---|---|
| Safari can't open the address | Tailscale app connected? `<server>` listed in it? MagicDNS on (§1.2)? Try `https://100.x.y.z/ui` with the server's Tailscale IP: if that works, it is DNS |
| Certificate warning | HTTPS certificates not enabled (§1.2), or `tailscale serve` not running: `tailscale serve status` on the host |
| Page loads, login doesn't stick | The cookie wasn't marked `Secure` or the browser rejected it. On the host: `sudo docker compose --project-directory /opt/agent-exchange logs hub \| grep -i forwarded`; the Hub must see `X-Forwarded-Proto: https` from a trusted network |
| "Log in to the chat room first" after it worked | The token was rotated or revoked, or 12 h passed with no use. Log in again |
| *offline* in the top bar, page still shows | Tailscale off, or the server's Tailscale key expired (§1.2, disable key expiry) |
| Everything worked yesterday, not today | `ssh <server-login> "tailscale status; tailscale serve status"` |

## 5. Decisions and open points

- **Reachability: Tailscale serve, not public Caddy** (Antonio, 2026-11-03). Only the team needs the room.
- **No cost** (Antonio, 2026-11-03): the Tailscale Personal plan, free, up to 6 users. No paid plan, no public DNS name, no certificate to buy.
- **Make the existing room installable, not a separate app** (2026-11-03): one UI to maintain, same login and
  live updates, and dictation needs nothing special.
- **Return on touch devices** (proposed): insert a line break; the Send button sends. On the laptop Return keeps
  sending.
- **Longer login on installed devices** (proposed): 30 days sliding instead of 12 hours, so the app on the phone
  doesn't ask for the token every morning. Rotating or revoking the token still ends it at once.
- **Tailnet account**: which account owns the tailnet, and whether Alex gets his own user on it (the free plan allows 6) or a
  shared machine. Needed before §1.5.
- **Notifications** for @mentions and approvals on the phone: a possible follow-up using web push (iOS 16.4+), not
  in this round.
