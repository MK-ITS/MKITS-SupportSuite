# Administration guide

> 🇩🇪 German version: [../de/administration.md](../de/administration.md)

For operators and Admins of an MKITS-SupportSuite server. Installation: [installation.md](installation.md).

> **Project status (0.1.0-dev):** this guide describes the target behavior so operators can plan ahead. The status column in section 1 shows what is available today.

## 1. Feature status

| Area | Status |
|---|---|
| Server container, nginx setup, health/version endpoints, configuration validation | ✅ available |
| Security headers, trusted reverse proxies, data directory, localization (EN/DE) | ✅ available |
| First-run setup, login, users, roles, TOTP 2FA, profile/language | ✅ available |
| IP bans, allow/deny lists, audit log with integrity check, e-mail notifications (admin UI) | ✅ available |
| Ad-hoc sessions: codes, customer portal, Windows client with consent, browser viewer (screen, input, chat, files, clipboard, shell), administrator mode | ✅ available (milestone M1) |
| Device groups, permissions, enrollment tokens, device list, supporter page *Devices* | ✅ available |
| Windows agent as a service (unattended access, consent policies, session window with chat/files/clipboard/shell) | ✅ available (see §5.2) |
| H.264 video (browsers with WebCodecs), DXGI screen capture on Windows, quality presets and 1:1 view in the viewer | ✅ available (Linux agents: H.264 if GStreamer with `x264enc` or `openh264enc` is installed, otherwise JPEG) |
| Admin terminal (SYSTEM/root) with its own permission *Admin shell* | ✅ available (installed agents; ad-hoc in administrator mode) |
| Rate limits, Prometheus metrics (`/metrics`), agent logging with log level | ✅ available (see §10, §12) |
| Agent auto-update (signed) | ✅ available once the release key is set up |
| MSI package | ✖ not planned – the EXE installs itself (ADR-0024) |
| Linux ad-hoc client (AppImage for x86_64 and arm64; X11 and Wayland desktops – on Wayland the desktop asks which screens to share): screen, input, chat, files, clipboard, terminal | ✅ available |
| Permanent Linux agent (systemd service, .deb; screen/input on X11 and Wayland desktops, root shell with *Admin shell*) | ✅ available (see §5.2) |
| Desktop viewer (Windows, Linux), session recording | ✅ available (see §9 for recordings) |
| Android agent | 🔜 in development, not part of the first release |

## 2. Concepts

**Roles**

| Role | Can |
|---|---|
| Guest (not logged in) | open the customer portal, enter a session code, download the client and receive support |
| User | everything a Guest can, plus log in, create ad-hoc sessions and connect as supporter to devices of groups they are permitted for |
| Admin | everything a User can, plus manage users, device groups, permanent devices, policies, IP bans, settings, audit log and recordings |

**Session kinds**

- **Ad-hoc:** a supporter creates a session and tells the customer an 8-digit code. The customer enters it on the portal, runs the downloaded client and approves the connection. Nothing stays installed.
- **Permanent:** an agent is installed on a device and enrolled into a **device group**. Authorized supporters can connect at any time according to the group's **consent policy**. The group's **Recording** setting decides whether its sessions are recorded: *Off*, *Optional* (the supporter chooses *Connect and record*) or *Always*.

**Consent policies** (per device group): *Ask* (end user must approve), *Notify* (banner only), *Silent* (no prompt – use only where legally permitted, e.g. unattended servers). Ad-hoc sessions always use *Ask*. A visible banner and an *End session* button are always present on the end device. A changed policy applies to every session that starts afterwards; running sessions keep theirs.

**Security model in one sentence:** all traffic runs over HTTPS/WSS 443 through your server, session content is end-to-end encrypted between agent and viewer, so the server cannot read it – except for sessions you explicitly record (announced to all participants).

## 3. First login and two-factor authentication

1. Create the first Admin with the setup token (installation guide, section 7).
2. Scan the QR code with an authenticator app (e.g. Microsoft Authenticator, Aegis, 2FAS) and store the **recovery codes** safely. New recovery codes (page *Two-factor authentication*) need a current authenticator code or one of the old recovery codes.
3. Choose your interface language (English/German) in the profile. Without a profile setting, the browser language is used.

## 4. Users

*Administration → Users*

- **Create user:** user name, e-mail, display name (shown to customers in the consent dialog), role, language. The server generates an initial password, which is shown **once** – pass it on securely; the user changes it under *My account*.
- **Edit:** changes the user name, e-mail address and display name; the user stays logged in. Use the new user name for the next login. In a session that is already running, the customer keeps seeing the name that was shown when asked for consent.
- **Reset password:** generates a new password (shown once) and unlocks the account. Everyone logged in with the old one is out: pages within a minute, connections to running sessions at once.
- **Reset 2FA:** removes the authenticator; Admins are forced to set it up again at the next login. All existing logins of that user are signed out within a minute, and their connections to running sessions end at once.
- **Make admin / make user:** changes the role; the user has to log in again and open running sessions anew.
- You cannot disable, demote or delete yourself, and the last active Admin is protected.
- **Locked out yourself?** If no other Admin can reset your account (forgotten password, lost authenticator and recovery codes, locked or disabled), run this on the server: `sudo docker compose exec server dotnet MKITS.SupportSuite.Server.dll recover-admin <your user name>`. It prints a new password (shown once), unlocks and enables the account and removes two-factor authentication: log in, set it up again and change the password. It works only for Admin accounts. It is audited as `user.recovered`, and all Admins get an e-mail. If your address is IP-banned after many attempts, add it to `Mkits__IpBan__AllowList__0` or wait for the ban to end.
- **Confirmation with the second factor:** changes of access ask for the current authenticator code (or a recovery code) first – users (create, edit, disable, delete, role, reset password or 2FA), devices and groups (approve, disable, remove, move, permissions, consent policy, enrollment tokens) and IP bans (lift, allow and deny lists). One confirmation covers further changes in the same browser tab for 10 minutes; wrong codes count like failed logins (lockout, IP ban). This protects an unattended admin screen and a stolen login cookie.
- **Disable user:** blocks login immediately and removes the user from every session they are connected to (the customer's side sees them leave). Pages they still have open stop showing sessions and devices within seconds. Session codes that no customer has used yet become invalid. Disabled users keep their audit history.
- **Delete user:** removes the account with its password, second factor and permissions for good, and the user from every session they are connected to; unused codes become invalid. Ended sessions, recordings and the audit log stay until their retention period ends (section 11); the audit log shows the user name with *(deleted)*. Revoke enrollment tokens the person knew. If someone may come back, disable the account instead.
- **What ends with a login:** logging out, changing the password and setting up two-factor authentication also end the viewers opened with the logins concerned – in the browser and in the desktop viewer. The session itself goes on, and the supporter can open it again after logging in.
- **2FA policy:** mandatory for Admins (admin pages are not accessible without it); Users can enable it under *My account*. To make it mandatory for Users too, set `Mkits__Security__RequireTwoFactorForUsers=true`: Users without 2FA are then sent to the set-up page after login and cannot use sessions or devices until it is set up.
- **Passwords:** at least 12 characters, no composition rules (long passphrases are better). After 10 wrong attempts an account is locked for 15 minutes (in addition to IP bans).

## 5. Devices and permanent access

### 5.1 Device groups

*Device administration* (`/admin/devices`) – typically one group per customer or site.

| Setting | Meaning |
|---|---|
| Consent of the user at the device | **Ask every time** (Yes/No message on the device; nobody logged on → declined), **Notify only** (message, no question), **Silent** (nothing – only where legally allowed, e.g. unattended servers) |
| New devices need approval | new devices stay *awaiting approval* until an Admin approves them |
| Permissions | per User: View, Control, Files, Shell, Admin shell, Clipboard (every permission includes View, *Admin shell* also includes Shell; Admins always have all). The server and the agent enforce them per function. Taking a permission away (or the Admin role, or moving the device to another group) also removes a supporter who is in a session on the device right now; they can join again with what is left. **Admin shell** opens command lines as SYSTEM (Windows) or root (Linux) – full control of the device; on Linux every shell of the installed agent is a root shell and needs it (ADR-0029). Grant it sparingly. |

### 5.2 Enrolling devices

Create an **enrollment token** in the group (validity, number of devices). It is shown **once**, together with the install command. Then:

- **Windows** (10 / Server 2016 or newer, x64): download `MKITS-Agent.exe` (link next to the token) and run in an **administrator** command prompt, or via your software deployment / RMM tool:
  `MKITS-Agent.exe --install --server https://support.example.com --token <token>`
  The agent installs itself to `%ProgramFiles%\MKITS-SupportSuite\Agent`, registers the service **MKITS SupportSuite Agent** (automatic start, restarts on failure) and enrolls. Identity and settings are stored DPAPI-protected in `%ProgramData%\MKITS-SupportSuite\agent` (SYSTEM and Administrators only); the log is `agent.log` there. Running `--install` again updates the agent and keeps the identity (`--reenroll` forces a new enrollment, a token is needed then). Remove with `MKITS-Agent.exe --uninstall`. **Updates:** installed agents update themselves from the server (checked every few hours, only outside of sessions) once your server runs a newer image – provided the image is signed with the project's release key (ADR-0023); otherwise run `--install` again with the new EXE. If the new version does not connect to the server within three minutes, the previous one is restored and that version is skipped for a day (ADR-0036; see `agent.log`).
  Screen, mouse and keyboard work also at the logon screen, on the lock screen and with UAC prompts (Ctrl+Alt+Del included). When a user is logged on, a session window appears for the duration of a session (hidden under *Silent*): chat, file transfer, clipboard and the shell run there with **that user's** rights. Without a logged-on user only screen and input are available. The agent shows the **physical console session** only (ADR-0001), not Remote Desktop (RDP) sessions: on a server used over RDP, or a terminal server, the supporter sees the console's login screen, not the RDP users' desktops – use the **Admin terminal** there (permission *Admin shell*; a normal terminal needs a user logged on at the console). On a Windows client, an RDP connection takes over the console: while it lasts the supporter sees the login screen, and signing in there ends the RDP user's connection.

#### Mass deployment (Intune, GPO, RMM)

There is no MSI package (ADR-0024); the EXE installs itself. Use a token with a short lifetime and a limited number of devices – deployment configurations are readable by other administrators (Intune) or all domain users (SYSVOL). For broad rollouts enable *New devices need approval*. Revoke the token afterwards.

- **Intune (Win32 app):** package `MKITS-Agent.exe` with the *Microsoft Win32 Content Prep Tool*.
  Install command: `MKITS-Agent.exe --install --server https://support.example.com --token <token>` (install behavior: *System*).
  Uninstall command: `"%ProgramFiles%\MKITS-SupportSuite\Agent\MKITS-Agent.exe" --uninstall`.
  Detection rule: file `%ProgramFiles%\MKITS-SupportSuite\Agent\MKITS-Agent.exe` exists.
- **GPO (computer startup script):** put `MKITS-Agent.exe` on a share readable by *Domain Computers* and add a startup script:
  ```bat
  sc query MKITSAgent >nul 2>&1 || "\\fileserver\deploy$\MKITS-Agent.exe" --install --server https://support.example.com --token <token>
  ```
- **RMM / software deployment:** run the install command as SYSTEM or Administrator.

Exit codes: `0` ok, `2` invalid arguments, `5` not elevated, `6` service error, `7` file error. Details are in `%ProgramData%\MKITS-SupportSuite\agent\agent.log`.

**Log level:** the agent log records connections, enrollment, sessions, joining and leaving supporters (with their permissions) and consent decisions – never tokens, codes or session contents. For more detail add `"LogLevel": "Debug"` to the agent configuration (`agent.json` in the data folder on Windows, `/etc/mkits-agent/agent.json` on Linux) and restart the service; `"Warning"` records only problems. Reinstalling keeps the setting.

- **Linux** (Debian 12+, Ubuntu 22.04+; x86_64 or arm64, e.g. Raspberry Pi OS 64-bit): download `mkits-agent_amd64.deb` or `mkits-agent_arm64.deb` (links next to the token) and run as root:
  ```bash
  sudo apt install ./mkits-agent_amd64.deb   # or ./mkits-agent_arm64.deb
  sudo mkits-agent --install --server https://support.example.com --token <token>
  ```
  The package installs the agent to `/opt/mkits-agent` and the systemd service **mkits-agent** (starts at boot, restarts on failure); `--install` stores server and token and enrolls the device. Configuration (`/etc/mkits-agent`) and identity (`/var/lib/mkits-agent`) are readable by root only; the token is deleted after enrollment. Log: `journalctl -u mkits-agent`. `--reenroll` forces a new enrollment, `sudo mkits-agent --uninstall` disconnects the device, `sudo apt purge mkits-agent` removes everything. **Updates:** like on Windows, installed agents update themselves from the server (signed package, only outside of sessions; log: `journalctl -u 'mkits-agent-update-*'`) – provided the image is signed with the project's release key (ADR-0023). If the new version does not connect to the server within three minutes, the previous program folder is restored and that version is skipped for a day (ADR-0036; `dpkg` still lists the new version until the next update). Otherwise install the newer package manually (`sudo apt install ./mkits-agent_amd64.deb`); the service restarts with it.
  Screen, mouse and keyboard work while a user is logged on – on **X11** directly (follows logouts and user switches), on **Wayland** (GNOME, KDE) through the desktop's screen-sharing portal: the first time, the logged-on user must allow sharing and remote control in the desktop's dialog; the agent then keeps the permission where the desktop supports it (otherwise the dialog appears at every session – unattended access on Wayland therefore depends on the desktop). The **login screen** works when it runs on X11 (LightDM, SDDM, GDM with Wayland disabled): with nobody logged on, the supporter sees and controls it, e.g. to log in (consent policy *Ask every time* is declined there – nobody is logged on to ask). GDM's default Wayland login screen offers no way in. The session window (chat, files, clipboard; hidden under *Silent*) runs with the logged-on user's rights. **The remote shell runs as root** – on servers without a desktop it is the main tool. It therefore needs the *Admin shell* permission – *Shell* alone opens no shell on a device with the installed Linux agent (ADR-0029; ad-hoc sessions keep user shells with *Shell*); grant *Admin shell* only to people who may administer the device. Without a graphical session *Ask every time* is declined (nobody to ask); use *Notify only* or *Silent* for servers.
  Exit codes: `0` ok, `2` invalid arguments, `5` not root, `6` systemd error, `7` file error (or package missing).
- **Android:** in development (Phase 12), not part of the first release; the app is not offered for download yet.

Tokens are stored only as hashes and can be revoked. Revoke tokens after a rollout.

*Devices* also lists **unknown computers**: installed agents that were refused within the last hour because their device does not exist here – removed while the agent stayed installed, or enrolled after the backup that was restored. Names and versions are what the computers say, nothing is verified.

**Networks with a web proxy:** agents and clients connect through the system's proxy, as the browser does, and sign in to it with the Windows account when it asks (NTLM/Kerberos). The proxy must let WebSockets through to port 443 (a `CONNECT` tunnel) and must not break up TLS – otherwise the client reports that the server's certificate could not be verified. The ad-hoc client uses the customer's own proxy settings. The **installed agent runs as a service** and does not see a user's settings: set the proxy machine-wide – Windows: `setx /M HTTPS_PROXY http://proxy.example.com:3128`, then restart the service *MKITS SupportSuite Agent* (the machine account signs in to the proxy, if it requires a sign-in); Linux: `sudo systemctl edit mkits-agent`, add `[Service]` and `Environment=HTTPS_PROXY=http://proxy.example.com:3128`, then `sudo systemctl restart mkits-agent`. Updates are downloaded through the same proxy.

### 5.3 Managing devices

A new device has its computer name (e.g. `DESKTOP-8F3K2L1`); *Rename* gives it one your supporters recognize. It stays when the computer reconnects or updates. The device list shows the group, OS, agent version, last seen (when its last connection ended; a connected device is shown as online) and last IP; search it by name, group, system, version or address and filter it by status. A notice above it counts the devices awaiting approval and shows them with one click. Actions: approve, move to another group, disable (ends a running session and disconnects the device), remove (the agent must be enrolled again). Supporters see the devices they have access to on **Devices** (`/devices`) with the online state and connect or join a running session from there.

**Cloned machines:** the agent's identity (its device key) is stored on the machine. A VM or disk image cloned *after* enrolling carries the same identity, and both copies appear as one device that switches between them (the older connection waits five minutes before trying again; the server log shows "connected again … cloned?"). Clone first, then enroll each machine separately – or, on a clone made after enrolling, remove the agent's data and enroll it with a new token.

**Changing the server's address:** installed agents keep the address they were installed with and never learn a new one by themselves – an update does not change it either. Choose the final host name before you roll out agents. If it has to change later:
- Serve both names as long as agents still use the old one: both DNS records point at the server, nginx lists both in `server_name` in **both** `server` blocks of `/etc/nginx/sites-available/mkits.conf` (`server_name new.example.com old.example.com;` – otherwise requests for the new name can land in another or the default site), and the TLS certificate covers both (`sudo certbot --nginx -d new.example.com -d old.example.com`, then `sudo nginx -t && sudo systemctl reload nginx`). Agents and links to the old name keep working. Users log in again under the new name (the login is bound to the host name).
- Move each device to the new name by running the install command again with the new address and **without** a token – the device keeps its identity, group and permissions: `MKITS-Agent.exe --install --server https://new.example.com` (Windows, as Administrator; also through your software distribution) or `sudo mkits-agent --install --server https://new.example.com` (Linux). Afterwards set the public address to the new name (`MKITS_PUBLIC_BASE_URL` in `.env`, i.e. `Mkits__PublicBaseUrl`) and restart the container (`sudo docker compose up -d`).
- Only when no device uses the old name any more (the device list shows when each was last seen), remove the old name.
- Agents built for specific servers (`MkitsAllowedServers`, signed release builds) accept only the hosts they were built for: the new name must be one of them, otherwise they refuse to connect (`Error_ServerNotAllowed`).
- Moving to a *different* server installation (a new database) is not a change of address: the devices are unknown there and must be enrolled again with a token of the new server (`--reenroll`).

## 6. Ad-hoc support workflow

The step-by-step guides for daily work are the [supporter guide](supporter.md) and the
[customer guide](customer.md) (to send to customers). In short:

1. *Sessions → New ad-hoc session*, optionally a note (e.g. ticket number), *Create session code*. The code is valid
   for 10 minutes, can be used once and is shown only once; codes you no longer need can be revoked.
2. The customer opens `https://support.example.com`, enters the code, downloads and runs the client (Windows EXE,
   Linux AppImage); it shows the supporter's name and the server address and asks for consent.
3. The supporter opens the session in the browser and – if the case is sensitive – compares the 6-digit **security
   code** with the customer: it proves that nobody (not even a compromised server) sits in between.
4. Tools: monitor, picture quality, 1:1 view, Ctrl+Alt+Del/Win/Alt+Tab, chat, files, clipboard, terminals; on
   Windows the customer can *Restart with administrator rights* (UAC) for security prompts, the lock screen and the
   admin terminal.
5. Ending the session closes the client; nothing stays installed.

## 7. Security administration

### 7.1 IP bans

Failed logins, wrong 2FA codes, wrong session codes (not a code that was already used – a customer who starts the client twice or enters the code again is told so instead), unknown enrollment tokens and invalid device signatures are counted per IP address (IPv6 per /64 network). Defaults: **5 failures within 10 minutes → blocked for 7 days.** A ban blocks everything from that address – also the installed agents and supporters behind it.

A blocked person in a browser sees a page *Access blocked* with their address (no reason, no duration), so a customer can read it out to you; search for that address on the *IP bans* page.

A genuine enrollment token that has expired, been revoked or used up is refused **without counting**: a deployment that still runs after you revoked its token (an Intune assignment, a GPO startup script on new computers) would otherwise ban your customer's office after five devices. The server log names the token and its group (*Enrollment from … refused: enrollment token … is revoked*); create a new token if those devices should enroll.

*IP bans* (top navigation): view active bans (the newest 200; search by an IP address to find the ban that covers it – also the /64 of an IPv6 address – or by text), lift a ban (every active ban of that network), ban a network manually (duration in days, 0 = permanent), manage allow and deny entries. Entries from the configuration are shown read-only.

- **Allow list:** networks that are never banned (e.g. your office). Do not add networks you do not control.
- **Deny list:** networks that are always rejected.
- A ban, a deny entry or the removal of an allow entry that would block the address you are working from is refused.

Every ban and unban is written to the audit log; Admins can receive e-mail notifications (section 8).

### 7.2 Reverse proxy trust

The server only accepts client IP addresses from the proxies configured in `Mkits__ReverseProxy__*` (installation guide, section 8). Check after installation that the audit log shows real client IPs, not `172.30.80.1`.

### 7.3 Recommendations

- Keep the number of Admins small; use personal accounts only.
- Use *Silent* consent only for unattended servers and where legally permitted (inform users, works council).
- Review the audit log regularly and run the integrity check.
- Keep the host updated (`unattended-upgrades`) and update MKITS promptly.
- Back up the data volume daily (`mkits-backup.sh`, installation guide § 10) to another disk; protect backups (they contain keys).

## 8. E-mail notifications

Configured via environment variables; *Settings* (top navigation) shows the effective values and sends a test e-mail to you:

```ini
Mkits__Smtp__Host=smtp.example.com
Mkits__Smtp__Port=587
Mkits__Smtp__Security=StartTls        # StartTls | SslOnConnect | None
Mkits__Smtp__UserName=mkits@example.com
Mkits__Smtp__Password=…               # better: Docker secret / .env with chmod 600
Mkits__Smtp__From=MKITS Support <mkits@example.com>
```

Notifications are sent to every active Admin with an e-mail address, in the Admin's UI language. Currently: automatic IP bans, devices awaiting approval (at most one e-mail per 10 minutes, with the number of all waiting devices – a roll-out does not send hundreds), a failed integrity check of the audit log (checked daily, see section 9), a data volume that is almost full (at most once a day, see section 9), a TLS certificate that expires within `Mkits__CertificateCheck__WarnDays` (default 14) days (checked daily – Let's Encrypt no longer sends reminders itself; the server checks its public address from inside the container, and where that is not reachable it only logs one line), a damaged database (read through once a day), a server clock that is wrong by more than a minute (compared once a day with the time in the answer of the release check), a server date that jumped ahead (see `Mkits__History__RetentionDays` in section 10) and a newer server release (checked daily, once per release – repeated as a reminder after the history retention period if the server still runs the older version; turn off with `Mkits__Updates__CheckForServerUpdates=false`). IP ban e-mails are limited to `Mkits__Smtp__MaxNotificationsPerHour` (default 20) per hour, so an attack cannot flood your mailbox; the other notifications are rare by design and always sent – an attack that bans many addresses cannot suppress them. If the mail server refuses an e-mail, it is tried twice more (after 30 seconds and 2 minutes); a failure for one Admin does not affect the others.

## 9. Audit log and recordings

- *Audit log* (top navigation): filter by event type and free text (user, device or group name, IP, IDs, details), newest first, 50 per page. The log is hash-chained; *Verify integrity* detects modified or deleted entries. The server also checks it once a day by itself: if an entry was changed or removed, it logs an error, e-mails the Admins and does not delete old audit entries for 30 days, so you can export them as evidence; then the retention goes on. *Export CSV* downloads all entries that match the current filters (oldest first, UTF-8; columns `id, timestamp_utc, event_type, actor_type, actor_id, actor_name, ip, target_type, target_id, details, previous_hash, hash`), e.g. for archiving or a SIEM. Values that a spreadsheet would run as a formula are prefixed with `'`. Every export is itself recorded (`audit.exported`).
- *Recordings* (Admin → Recordings): play back or delete recorded sessions. The player shows the still images of the customer's screen over time next to chat, file transfers and events; keystrokes and terminal contents are not recorded. The list names the customer (your note, else the computer) and the supporter. Opening a recording (`recording.viewed`) and deleting it (`recording.deleted`) are audited; a session that is still being recorded has to end before its recording can be deleted. *Incomplete* means that the end is missing (size limit, low disk space, a storage error, or the server stopped unexpectedly). Recordings are deleted automatically after the retention period. If the server cannot store a recording (disk full, folder not writable), the recording ends there (if it had already started, it is marked as truncated; otherwise none is created); the session itself goes on and the server logs an error. To keep this from happening, the server watches the free space of the data volume (every 15 minutes): below `Mkits__Storage__MinFreeMegabytes` (default 2048 MB) running recordings stop for good (marked as truncated, audited as `recording.truncated` with reason `disk_space`), new ones end right after they start, the Admins get an e-mail (at most once a day) and `/health` reports `Degraded`. The remaining room is kept for the database – logins, the audit log and sessions go on working. Free space by deleting recordings, shortening `Mkits__Recording__RetentionDays` or enlarging the volume; then new sessions are recorded again. Which sessions are recorded: see `Mkits__Recording__*` below.

## 10. Settings reference

Environment variables (`Section__Key`) override settings from the admin UI. ✅ = available today, 🔜 = planned (name may still change until the feature is released).

| Setting | Default | | Description |
|---|---|---|---|
| `Mkits__PublicBaseUrl` | – | ✅ | public URL of the server |
| `Mkits__DataDirectory` | `/data` | ✅ | data directory |
| `Mkits__ReverseProxy__KnownProxies__N` | – | ✅ | trusted proxy IPs |
| `Mkits__ReverseProxy__KnownNetworks__N` | – | ✅ | trusted proxy networks (CIDR) |
| `Mkits__ReverseProxy__ForwardLimit` | `1` | ✅ | proxy hops |
| `Mkits__IpBan__MaxFailures` | `5` | ✅ | failures before a ban |
| `Mkits__IpBan__Window` | `00:10:00` | ✅ | counting window |
| `Mkits__IpBan__BanDuration` | `7.00:00:00` | ✅ | ban length (d.hh:mm:ss) |
| `Mkits__IpBan__IPv6PrefixLength` | `64` | ✅ | IPv6 aggregation |
| `Mkits__IpBan__AllowList__N` / `DenyList__N` | – | ✅ | CIDR lists (in addition to the admin UI) |
| `Mkits__RateLimits__Enabled` | `true` | ✅ | in-app rate limits per client (in addition to nginx); loopback and the IP allow list are exempt |
| `Mkits__RateLimits__AuthPerMinute` | `20` | ✅ | login, 2FA, setup and session-code submissions per client and minute (then HTTP 429) |
| `Mkits__RateLimits__ConnectionsPerMinute` | `300` | ✅ | agent/viewer WebSocket connection attempts per client and minute – raise it if many installed agents share one NAT address |
| `Mkits__Metrics__Enabled` | `false` | ✅ | Prometheus endpoint `/metrics` (see § 12) |
| `Mkits__Metrics__AllowedNetworks__N` | – | ✅ | networks that may scrape without a token (loopback always), e.g. the Docker network of Prometheus `172.18.0.0/16` |
| `Mkits__Metrics__Token` | – | ✅ | bearer token (≥ 32 characters) for scrapers outside those networks |
| `Mkits__Sessions__CodeLength` | `8` | ✅ | digits of ad-hoc codes (6–12) |
| `Mkits__Sessions__CodeLifetime` | `00:10:00` | ✅ | validity of unused codes |
| `Mkits__Sessions__MaxActiveCodes` | `50` | ✅ | server-wide limit of open codes (with 8 digits at most 1000) |
| `Mkits__Sessions__MaxActiveCodesPerUser` | `10` | ✅ | open codes per supporter |
| `Mkits__Sessions__ConsentTimeout` | `00:02:00` | ✅ | time for the end user to approve |
| `Mkits__Sessions__SuspendGracePeriod` | `00:03:00` | ✅ | how long a session waits for the customer's computer after a lost connection, and for how long (5 minutes at most) a supporter comes back without the customer being asked again |
| `Mkits__Sessions__MaxDuration` | `08:00:00` | ✅ | maximum session length |
| `Mkits__Security__RequireTwoFactorForUsers` | `false` | ✅ | 2FA also for Users: without it they are sent to the set-up page after login and can open no session, device list or viewer |
| `Mkits__Smtp__Host`, `__Port` (587), `__Security` (StartTls), `__UserName`, `__Password`, `__From` | – | ✅ | e-mail (section 8); empty Host = disabled |
| `Mkits__Smtp__MaxNotificationsPerHour` | `20` | ✅ | flood protection: IP ban e-mails per hour (all recipients together) |
| `Mkits__Updates__CheckForServerUpdates` | `true` | ✅ | asks the GitHub release feed once a day (outbound https to `api.github.com`) and e-mails the Admins about a newer release; `false` where the server must not reach the internet |
| `Mkits__Updates__ReleasesUrl` | GitHub API, latest release of MK-ITS/MKITS-SupportSuite | ✅ | release feed (https) – for a fork |
| `Mkits__Recording__AdHoc` | `Off` | ✅ | ad-hoc sessions: `Off`, `Optional` (the supporter ticks *Record this session* when creating the code) or `Required` (every session; ADR-0031). Installed devices follow their group's *Recording* setting |
| `Mkits__Recording__RetentionDays` | `30` | ✅ | recordings are deleted after this many days |
| `Mkits__History__RetentionDays` | `90` | ✅ | audit entries, ended sessions and expired or lifted IP bans are deleted after this many days (`0` = keep forever; the deletion itself stays in the audit log, the integrity check still passes – ADR-0035). Export the audit log first if you must keep it longer. If the server's date jumps ahead (more than a day while it runs, or more than 7 days after the last audit entry at the start), nothing is deleted for a day – recordings neither – and the Admins get an e-mail: a wrong date would otherwise delete everything |
| `Mkits__Recording__MaxBytesPerSession` | `2147483648` | ✅ | size limit of one recording; the rest is dropped (audited as `recording.truncated`) |
| `Mkits__CertificateCheck__WarnDays` | `14` | ✅ | warn the Admins this many days before the TLS certificate of the public address expires (section 8); `0` = off |
| `Mkits__Storage__MinFreeMegabytes` | `2048` | ✅ | free space kept on the data volume: below it recordings stop and the Admins are warned (section 9); `0` = off |
| `Mkits__Branding__OrganizationName` | – | ✅ | your organization's name in the header, page titles and on the portal ("Remote support by …"); ADR-0034 |
| `Mkits__Branding__LogoFile` | – | ✅ | logo shown in the header: file name of a PNG, JPEG or WebP image (≤ 512 KB) in `<data>/branding/`, e.g. `logo.png` (no SVG) |
| `Mkits__Branding__AccentColor` | – | ✅ | color of buttons and links, `#RRGGBB` (a lighter variant is used in dark mode) |
| `Mkits__Branding__PortalText` | – | ✅ | text for customers on the portal, e.g. how to reach your team (plain text, ≤ 1,000 characters) |

## 11. Data stored (privacy)

| Data | Purpose | Retention |
|---|---|---|
| User accounts (name, e-mail, password hash, 2FA secret) | login | until deleted |
| Devices (name, OS, agent version, last IP, last seen) | permanent access | until removed |
| Session metadata (who, when, which device, duration, IPs, consent result) | operation, audit | 90 days after the end (`Mkits__History__RetentionDays`); as long as its recording |
| Audit log | accountability | 90 days (`Mkits__History__RetentionDays`; 30 days longer if the daily integrity check finds damage) |
| Failed attempts | brute-force protection | in memory only, for the counting window (default 10 minutes) |
| IP bans | brute-force protection | while active, then 90 days (`Mkits__History__RetentionDays`) |
| Recordings (only if enabled, announced to participants) | documentation | 30 days (configurable) |

Session content (screen, keystrokes, files, chat, shell) of non-recorded sessions is end-to-end encrypted and **not** stored on the server. The daily update check (`Mkits__Updates__CheckForServerUpdates`) sends only the server's version to GitHub (and thereby its IP address) – no user, device or session data. The daily certificate check connects only to the server's own public address. You are the data controller; inform your users and customers accordingly.

## 12. Monitoring and logs

- Health: `https://support.example.com/health` (`Healthy` / `Degraded` / `Unhealthy`) – suitable for uptime monitoring. `Degraded` (still HTTP 200) means the data volume is low on free space and recordings have stopped; `Unhealthy` (HTTP 503) means the data directory is not writable.
- Version: `https://support.example.com/api/system/version`.
- Logs: `sudo docker compose -f /opt/mkits/docker-compose.yml logs -f server` (rotated by Docker: 5 × 20 MB).
- Logs never contain passwords, session codes, tokens or keys.
- Metrics (Prometheus): with `Mkits__Metrics__Enabled=true`, `GET /metrics` offers live sessions
  (`mkits_sessions_live`), connected installed agents (`mkits_devices_online`), open relay connections by role, relay
  traffic (`mkits_relay_bytes_total` by direction and role), dropped video frames, failed attempts by kind
  (`mkits_auth_failures_total`), automatic IP bans and the .NET runtime (`dotnet_*`). Only counts – no session ids,
  codes, names or addresses. Prometheus in the same Docker network scrapes the container directly (`server:8080`; add
  that network to `Mkits__Metrics__AllowedNetworks__0`); through nginx `/metrics` answers 404.
- Installed agents: `agent.log` (rotating) on Windows, `journalctl -u mkits-agent` on Linux.
