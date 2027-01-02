# Installation guide

> 🇩🇪 German version: [../de/installation.md](../de/installation.md)

This guide installs the MKITS-SupportSuite **server** on Ubuntu Server with Docker, behind nginx with a Let's Encrypt certificate.
Agents are installed on end devices later (see the [administration guide](administration.md), section 5).

> **Project status:** feature-complete for Windows and Linux ahead of the first release (0.x); see the feature status in the [administration guide](administration.md). Sections that describe planned behavior are marked *(planned)*.

## 1. Requirements

| Item | Minimum | Recommended |
|---|---|---|
| OS | Ubuntu Server 26.04 LTS (64-bit) | same |
| CPU / RAM | 2 vCPU / 2 GB | 4 vCPU / 4 GB |
| Disk | 20 GB | 50 GB + space for recordings |
| Network | public IPv4 (and/or IPv6), TCP **80** and **443** reachable | 100 Mbit/s symmetric (≈ 1–5 Mbit/s per active session) |
| DNS | a host name pointing to the server, e.g. `support.example.com` – choose the final name before you roll out agents (they keep it; administration guide § 5.3) | |

Only ports 80 (certificate validation and redirect) and 443 are needed. All agents and supporters connect via HTTPS/WSS on 443.

## 2. Prepare the server

```bash
sudo apt update && sudo apt full-upgrade -y
sudo timedatectl set-timezone Europe/Berlin      # optional, logs only

# Firewall: SSH, HTTP, HTTPS
sudo apt install -y ufw
sudo ufw allow OpenSSH
sudo ufw allow 80/tcp
sudo ufw allow 443/tcp
sudo ufw enable
```

## 3. Install Docker

Ubuntu's own packages are sufficient:

```bash
sudo apt install -y docker.io docker-compose-v2
sudo systemctl enable --now docker
docker compose version      # must print a version
```

(Alternatively use Docker's official repository – see docs.docker.com.)

## 4. Deploy the server container

```bash
sudo mkdir -p /opt/mkits && cd /opt/mkits
sudo curl -fsSLO https://github.com/MK-ITS/MKITS-SupportSuite/releases/latest/download/docker-compose.yml
sudo curl -fsSL -o .env https://github.com/MK-ITS/MKITS-SupportSuite/releases/latest/download/env.example
sudo chmod 600 .env
sudo nano .env
```

These files come with the latest release and run its image (`MKITS_IMAGE=…:0.1` receives the bug-fix releases of 0.1). Files from the `main` branch run `edge`, the development state – for testing only. A pre-release (`-rc`) has its files on its own page under *Releases*.

Set at least:

```ini
MKITS_PUBLIC_BASE_URL=https://support.example.com
```

Start it:

```bash
sudo docker compose pull
sudo docker compose up -d
sudo docker compose ps                     # STATUS must be "running"
curl -fsS http://127.0.0.1:8080/health     # → Healthy
```

The container:

- listens only on `127.0.0.1:8080` (not reachable from outside without nginx),
- runs as a non-root user with a read-only file system and no Linux capabilities,
- stores all persistent data in the Docker volume `mkits_mkits-data` (mounted at `/data`).

> **Building from source** instead of pulling the image: clone the repository, then in `deploy/docker/docker-compose.yml` replace `image:` by the commented `build:` section and run `docker compose up -d --build`.

## 5. Install nginx and the TLS certificate

```bash
sudo apt install -y nginx certbot

# 1) Obtain the certificate using the default nginx site (serves /var/www/html on port 80)
sudo certbot certonly --webroot -w /var/www/html -d support.example.com \
     --agree-tos -m admin@example.com --no-eff-email \
     --deploy-hook "systemctl reload nginx"

# 2) Install the MKITS site configuration
sudo curl -fsSL -o /etc/nginx/sites-available/mkits.conf \
     https://github.com/MK-ITS/MKITS-SupportSuite/releases/latest/download/mkits.conf
sudo sed -i 's/support.example.com/YOUR.HOST.NAME/g' /etc/nginx/sites-available/mkits.conf
sudo ln -s /etc/nginx/sites-available/mkits.conf /etc/nginx/sites-enabled/mkits.conf
sudo rm /etc/nginx/sites-enabled/default

# 3) Room for many connections: every agent and viewer holds a WebSocket, which takes two nginx connections (client
#    and server side). Ubuntu's default (768 per worker, 1024 open files) is not enough for a few hundred devices.
sudo sed -i -E 's/^([[:space:]]*)worker_connections[[:space:]]+[0-9]+;/\1worker_connections 8192;/' /etc/nginx/nginx.conf
if grep -qE '^[[:space:]]*worker_rlimit_nofile[[:space:]]' /etc/nginx/nginx.conf; then
  sudo sed -i -E 's/^([[:space:]]*)worker_rlimit_nofile[[:space:]]+[0-9]+;/\1worker_rlimit_nofile 16384;/' /etc/nginx/nginx.conf
else
  sudo sed -i '1i worker_rlimit_nofile 16384;' /etc/nginx/nginx.conf
fi

# 4) Test and activate
sudo nginx -t && sudo systemctl reload nginx
```

Certificates renew automatically (`certbot.timer`); nginx is reloaded by the deploy hook.

What the nginx configuration does:

- redirects HTTP to HTTPS, TLS 1.2/1.3 only, HSTS,
- forwards WebSockets (`/ws/`) with long timeouts and without buffering,
- sets `X-Forwarded-For` to the real client address (client-supplied values are discarded),
- rate-limits login and session-code endpoints (the server additionally bans abusive IPs).

## 6. Verify

```bash
curl -fsS https://support.example.com/health
curl -fsS https://support.example.com/api/system/version
```

Expected: `Healthy` and a JSON document with product, version and license.

## 7. First administrator

On first start without any administrator, the server writes a one-time **setup token** to its log:

```bash
sudo docker compose -f /opt/mkits/docker-compose.yml logs server | grep -i "setup token"
```

If several lines appear (the server was restarted in between), only the newest token is valid. Open `https://support.example.com/setup`, enter the token and create the first Admin account (two-factor authentication is mandatory for Admins). The token becomes invalid afterwards.

**Your own office:** if your supporters work from a network with a fixed public address, add it to the allow list right away – *IP bans* → allow list, or `Mkits__IpBan__AllowList__0=203.0.113.17/32` in `.env`. IP bans count per address, and your whole team shares that one: five mistyped passwords or authenticator codes within ten minutes would ban the office for seven days, with every supporter and Admin in it. Addresses on the allow list are never banned and are exempt from the app's rate limits (failed logins still lock the account after ten attempts). If it happened anyway: sign in from another network (e.g. a phone's hotspot) and lift the ban under *IP bans*, or add the address to `Mkits__IpBan__AllowList__0` and run `sudo docker compose up -d`. Only list networks you control.

## 8. Configuration

The server is configured with environment variables in `/opt/mkits/.env` / `docker-compose.yml` (format `Section__Key`, array items `Key__0`, `Key__1`, …). After changes: `sudo docker compose up -d`.
Invalid values stop the server at startup with a clear message in `docker compose logs server`.

| Variable | Default | Description |
|---|---|---|
| `Mkits__PublicBaseUrl` | – (required in Docker) | Public URL, e.g. `https://support.example.com` |
| `Mkits__DataDirectory` | `/data` | Data directory inside the container |
| `Mkits__ReverseProxy__KnownProxies__0…n` | – | Additional trusted proxy IPs |
| `Mkits__ReverseProxy__KnownNetworks__0…n` | `172.30.80.0/24` (compose) | Trusted proxy networks (CIDR) |
| `Mkits__ReverseProxy__ForwardLimit` | `1` | Number of proxy hops |

Further settings (IP bans, sessions, SMTP, retention) are listed in the [administration guide](administration.md#10-settings-reference).

> ⚠️ Only list your real proxies as trusted. If an untrusted address is listed, clients could fake their IP address and bypass IP bans.

### 8.1 Support clients for the customer portal

**The Windows client and the Linux client (AppImage, x86_64 and arm64) are included in the server image** (same version as the server): the customer portal offers them for ad-hoc sessions, and Admins download the Windows client as `MKITS-Agent.exe` and the Linux agent packages `mkits-agent_amd64.deb` / `mkits-agent_arm64.deb` for permanent devices (*Device administration* → create an enrollment token → links next to the token). Nothing needs to be copied.

Files in the data volume take precedence over the bundled ones – e.g. a code-signed build (ADR-0009) or clients for further platforms:

```bash
# Create the folders once
docker compose exec server mkdir -p /data/agents/windows-x64 /data/agents/linux-x64 /data/agents/linux-arm64 /data/agents/android
# Optional: your own (e.g. signed) Windows build instead of the bundled one
docker compose cp MKITS-Support.exe server:/data/agents/windows-x64/MKITS-Support.exe
# Linux clients (AppImage); Android (APK) once available
docker compose cp MKITS-Support-x86_64.AppImage server:/data/agents/linux-x64/MKITS-Support.AppImage
docker compose cp MKITS-Support-aarch64.AppImage server:/data/agents/linux-arm64/MKITS-Support.AppImage
docker compose cp MKITS-Support.apk server:/data/agents/android/MKITS-Support.apk
```

Remove a copied file again to return to the bundled version (otherwise an old copy would stay in use after server updates). *Administration → Settings → Support clients* shows which files were found. Customers download the file under a name that contains your server address and the session code (`MKITS-Support_support.example.com_12345678.exe`), so the client connects without further input. Files are read on every download – replacing them needs no restart.

> The bundled client is not code-signed yet: Windows SmartScreen may warn on first start (*More info → Run anyway*).

## 9. Updates

The server checks once a day whether a newer release exists and e-mails the Admins (section 8 of the administration guide; `Mkits__Updates__CheckForServerUpdates=false` turns this off, e.g. without internet access).

```bash
cd /opt/mkits
# make a backup first (section 10)
sudo docker compose pull
sudo docker compose up -d
sudo docker image prune -f
```

Database migrations run automatically at startup. Choose the image tag in `.env` (`MKITS_IMAGE=ghcr.io/mk-its/mkits-supportsuite-server:<tag>`): a version such as `0.1.0` stays fixed, `0.1` receives bug-fix releases of 0.1, `latest` follows every release, and `edge` follows the development state of `main`. Read the release notes on the project's [releases page](https://github.com/MK-ITS/MKITS-SupportSuite/releases) (also in `CHANGELOG.md`) before upgrading to a new minor or major version. The clients bundled in the image are updated with it; installed agents update themselves (signed updates).

## 10. Backup and restore

All state is in the volume `mkits_mkits-data` (database, keys, recordings, agent packages). **The keys are required** – without them existing logins, two-factor authentication (authenticators and recovery codes), device trust and recordings are lost.

Backup (short downtime, consistent) with the script from the repository. It stops the server only for the copy and always starts it again, keeps the newest 7 archives (`KEEP`), and refuses to run when the backup folder has less free space than the volume holds, or when the volume does not exist or holds no database:

```bash
cd /opt/mkits
sudo curl -fsSLO https://github.com/MK-ITS/MKITS-SupportSuite/releases/latest/download/mkits-backup.sh
sudo curl -fsSLO https://github.com/MK-ITS/MKITS-SupportSuite/releases/latest/download/mkits-restore.sh
sudo chmod 700 mkits-backup.sh mkits-restore.sh
sudo ./mkits-backup.sh /var/backups/mkits        # test run
# daily at 03:17:
echo '17 3 * * * root /opt/mkits/mkits-backup.sh /var/backups/mkits >> /var/log/mkits-backup.log 2>&1' | sudo tee /etc/cron.d/mkits-backup
```

Each archive is as large as the volume (recordings hardly compress), so 7 archives need about 7 × the volume. Keep the backup folder on **another disk** or copy the archives off the server: on the same disk they use the space the server needs, and below `Mkits__Storage__MinFreeMegabytes` free the server stops recordings (administration guide § 9). A backup on the server's own disk also does not survive the loss of that disk.

Next to each archive, the script saves your settings (`.env` and `docker-compose.yml`) as `mkits-config-….tar.gz`; they are not in the volume.

**Restore** – into the same or a newer server version (database migrations only run forward; an older server refuses a newer database and says so in its log):

```bash
cd /opt/mkits
sudo ./mkits-restore.sh /var/backups/mkits/mkits-data-YYYY-MM-DD_HHMMSS.tar.gz
```

The script reads the whole archive before it changes anything, asks, saves the current data as `mkits-before-restore-….tar.gz` in the same folder (`SAFETY_COPY=no` skips this, e.g. if the current data cannot be read), replaces the data and starts the server. If it fails half-way, the server stays stopped and the script says what to do. Delete the `mkits-before-restore` archive once everything works – it holds personal data.

On a **new machine**, set up Docker and nginx first (sections 2, 3 and 5), then unpack your settings instead of creating new ones, and restore. The DNS name has to point to the new machine; the agents connect to it by themselves:

```bash
sudo mkdir -p /opt/mkits && cd /opt/mkits
sudo tar xzf /path/to/mkits-config-YYYY-MM-DD_HHMMSS.tar.gz
# download mkits-restore.sh as above, then:
sudo ./mkits-restore.sh /path/to/mkits-data-YYYY-MM-DD_HHMMSS.tar.gz
```

**After a restore**, everything since the backup is undone:

- **Access that was revoked since then is valid again.** Check *Users* (removed or disabled accounts, roles, changed passwords), the permissions of the device groups and the enrollment tokens.
- **Devices enrolled since then are missing**, and their agents are refused. They try every five minutes; *Devices* lists them under *Unknown computers*. Run the install command there again with `--reenroll` and a new token.
- Devices removed since then are back in the list; their agents are usually gone. Remove them again.
- Recordings, sessions and audit entries since then are lost. If the backup is older than a week, the server takes that for a jump of its clock: it deletes nothing for a day and sends an e-mail (administration guide § 10, `Mkits__History__RetentionDays`).

The server reads through its database once a day and e-mails the Admins if it is damaged. Then stop the daily backup at once, or it replaces the last good archive, and restore the newest one from before the damage.

Store backups encrypted and off-site – they contain key material and, with the settings, the password of your mail server.

## 11. Uninstall

```bash
cd /opt/mkits
sudo docker compose down --volumes      # --volumes deletes ALL data irrevocably
sudo rm -rf /opt/mkits /etc/nginx/sites-enabled/mkits.conf /etc/nginx/sites-available/mkits.conf
sudo systemctl reload nginx
```

## 12. Troubleshooting

| Symptom | Cause / fix |
|---|---|
| `502 Bad Gateway` | container not running: `sudo docker compose ps`, `sudo docker compose logs server` |
| Container restarts in a loop | configuration error – the log names the invalid setting (`OptionsValidationException`) |
| … and the log says *The database was used by a newer server* | the image is older than the database, e.g. after going back to an earlier version: run the newer image again, or restore the backup made before the update (section 10) |
| `/health` returns `Unhealthy` | data volume not writable – check volume and ownership (`1654`) |
| the only Admin is locked out (password or authenticator lost) | `sudo docker compose exec server dotnet MKITS.SupportSuite.Server.dll recover-admin <user name>` (administration guide § 4) |
| `/health` returns `Degraded` | data volume almost full, recordings have stopped – free space (`sudo docker system df -v`, delete old recordings) or enlarge the volume (administration guide § 9) |
| Agents/viewers cannot connect (WebSocket errors) | nginx `/ws/` block missing or modified (Upgrade/Connection headers) |
| Some devices stay offline, nginx's error log (`/var/log/nginx/error.log`) says `worker_connections are not enough` or `Too many open files` | the connection limit of section 5 step 3 is missing: set `worker_connections` and `worker_rlimit_nofile` in `/etc/nginx/nginx.conf`, then `sudo nginx -t && sudo systemctl reload nginx` |
| Several supporters in one office get *429 Too Many Requests* (or *503*) when signing in or opening sessions | nginx limits requests and connections per address, and the office shares one: the limits in `mkits.conf` are sized for a team (20 sign-in submissions per minute, 100 concurrent requests, 500 WebSockets per address). An older `mkits.conf` had 10 per minute (counting the login page itself) and 50 connections – replace it with the current one from the release, or raise the numbers. |
| All requests appear to come from `172.30.80.1` | trusted proxy setting missing – keep `Mkits__ReverseProxy__KnownNetworks__0` from the compose file (the server log warns: "X-Forwarded-For from … which is not a trusted proxy"). Failed logins that still carry the address of a trusted proxy are never counted for IP bans, so a proxy that does not send `X-Forwarded-For` cannot get banned and lock everybody out |
| Certificate errors | `sudo certbot certificates`, `sudo certbot renew --dry-run` |
| Authenticator codes are refused for everybody, although they are right | the server's clock is wrong; the message on the login page shows its time. Check the host: `timedatectl` should say `System clock synchronized: yes`, otherwise `sudo timedatectl set-ntp true`. Until then, log in with a recovery code |
