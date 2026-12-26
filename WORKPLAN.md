# MKITS-SupportSuite – Work Plan

> Living work file. Source of truth for scope, decisions, open questions and the task roadmap.
> Written in English (project rule: everything internal is English). UI languages: German + English.
> Audience: the project owner **and future AI agents** that continue development.
> License: **AGPL-3.0**.

- **Created:** 2026-10-17 · **Last update:** 2026-10-17
- **Status:** Phases 1–3 done, Phase 4 (identity & security) done; Phase 5 (session broker & relay) done on the server; Phase 6 (web UI) mostly done; Phase 7 (agent core) in progress
- **Requirements source:** `_system_prompt.md`

---

## 1. Goal (summary of requirements)

Self-hosted remote support / remote maintenance suite (comparable to ConnectWise ScreenConnect, RustDesk).

| Area | Requirement |
|---|---|
| Client platforms | Windows 10 x64+ / Server 2016+, Linux (Debian, Ubuntu), Android 10+ |
| Session types | Graphical remote control of the **physical console session** (incl. login screen / UAC) **and** remote shell |
| Ad-hoc support | Supporter creates a session code → end user enters it on the web portal, downloads the client, session starts |
| Unattended access | Permanent connections to managed devices (set up by Admins), organized in device groups |
| Server | Ubuntu Linux 26.04+, delivered as Docker / Compose, web UI for administration and client join |
| Network | Behind reverse proxy (nginx) for HTTPS; **everything over 443** (relay only) |
| Roles | `Guest` (unauthenticated, customer view), `User` (customer view + act as supporter), `Admin` (User + permanent connections + administration) |
| Brute-force protection | fail2ban-like: after N failed logins (default 5) block source IP for 1 week; whitelist + blacklist configurable; e-mail notification |
| OS security | Respect UAC / secure desktop on Windows and equivalents on other OSes |
| Code quality | Modular, maintainable, human-readable |
| Docs | English, structured so AI agents can maintain/extend the project |
| Repository | Public GitHub repository (open source from day one), GitHub Actions CI |

---

## 2. Architecture

```
                         Internet (TCP 443 only)
                                  │
                           ┌──────▼──────┐
                           │   nginx     │  TLS termination, WebSocket upgrade,
                           │ (rev.proxy) │  X-Forwarded-For
                           └──────┬──────┘
                                  │ http://mkits-server:8080 (Docker network)
 ┌────────────────────────────────▼───────────────────────────────────┐
 │           MKITS Server – ASP.NET Core (.NET 10), Docker            │
 │  ┌────────────┐ ┌─────────────┐ ┌──────────────┐ ┌───────────────┐ │
 │  │ Web UI     │ │ REST API    │ │ Session      │ │ Relay         │ │
 │  │ Admin /    │ │ (auth, mgmt)│ │ Broker       │ │ (WSS streams, │ │
 │  │ Supporter /│ │             │ │ (codes,      │ │ E2E-encrypted │ │
 │  │ Portal     │ │             │ │ lifecycle)   │ │ payload)      │ │
 │  └────────────┘ └─────────────┘ └──────────────┘ └───────────────┘ │
 │  ┌────────────┐ ┌─────────────┐ ┌──────────────┐ ┌───────────────┐ │
 │  │ Identity   │ │ IP Ban      │ │ Device       │ │ Audit Log,    │ │
 │  │ Roles, TOTP│ │ Service     │ │ Registry,    │ │ Recordings,   │ │
 │  │            │ │ + SMTP      │ │ Groups,Update│ │ Mail          │ │
 │  └────────────┘ └─────────────┘ └──────────────┘ └───────────────┘ │
 │               SQLite (EF Core, WAL) on Docker volume               │
 └────────────────────────────────────────────────────────────────────┘
        ▲ WSS                                         ▲ WSS
        │                                             │
 ┌──────┴─────────────────────┐            ┌──────────┴────────────────┐
 │ Agents (end devices)       │            │ Viewers (supporter)       │
 │ - Windows: C#, service +   │            │ - Browser (primary, M1)   │
 │   per-session helper       │            │ - Native app (C#,         │
 │ - Linux: C#, systemd,      │            │   Avalonia, later)        │
 │   X11 + Wayland            │            └───────────────────────────┘
 │ - Android: Kotlin app      │
 └────────────────────────────┘
```

Key design points:
- **Single public port 443, relay only.** Agents and viewers connect outbound via WebSocket Secure through nginx. No inbound ports on end devices, no UDP/STUN/TURN.
- **Tech stack:** .NET 10 LTS / C# for server, Windows/Linux agents and native viewer. **Exception: Android agent in Kotlin** (direct access to MediaProjection, AccessibilityService). Shared protocol definition (e.g. Protobuf) so C#, Kotlin and TypeScript (browser) stay in sync.
- **Generic signed client binary.** Session code passed via file name (e.g. `MKITS-Support_123456.exe`) or typed in; the binary never needs per-session re-signing.
- **Windows privileged model:** service as `LocalSystem` launches a helper into the active console session (`WTSGetActiveConsoleSessionId` + `CreateProcessAsUser`) → secure desktop (UAC, login screen) capture/control and Ctrl+Alt+Del (`SendSAS`). Ad-hoc client runs unelevated by default and offers "restart elevated".
- **End-to-end encryption:** agent and viewer agree on a session key (ECDH, X25519/P-256 via WebCrypto in browser) and encrypt the payload (AES-GCM); the server only routes. Fingerprint shown to both sides.
- **Session recording vs. E2E (design conflict):** with E2E the server cannot record. Recording is therefore done **by the viewer/agent** and uploaded encrypted, or recording is a group policy that requires it explicitly. → To be specified in ADR (task 2.4).
- **Reverse proxy awareness:** trusted-proxy list; real client IP from `X-Forwarded-For` only from trusted proxies (required for IP bans).
- **IP Ban Service** covers login, TOTP, session-code entry (anti code guessing), agent enrollment.
- **SQLite** keeps the deployment simple; data access via EF Core behind repository interfaces so PostgreSQL can be added later if scale requires it.

---

## 3. Open questions

Answered questions are moved to section 4. Remaining questions use the **proposed default** until confirmed.

| ID | Question | Proposed default |
|---|---|---|
| Q20 | Branding: logo, colors, domain for test/production (e.g. `support.mk-itsolutions.tech`)? | Placeholder branding, configurable by the operator – implemented from the configuration and shown in the admin settings (ADR-0034) |

---

## 4. Decisions (ADR log)

Decisions are recorded here and as individual files under [`docs/adr/`](docs/adr/README.md).

| ADR | Q | Decision |
|---|---|---|
| ADR-0000 | – | License AGPL-3.0; English for code/docs; UI German + English (per-user UI culture) |
| ADR-0001 | Q1 | Both: graphical remote control of the physical console session **and** remote shell |
| ADR-0002 | Q2 | .NET 10 / C# for server, Windows/Linux agents, native viewer; Android agent native Kotlin (Q12) |
| ADR-0003 | Q3 | Viewer: browser (primary, part of M1) **and** native viewer app (later) |
| ADR-0004 | Q4 | Ad-hoc: supporter creates the session code, customer enters it on the portal |
| ADR-0005 | Q5 | Transport: relay-only via WSS over port 443, no P2P |
| ADR-0006 | Q6 | Database: SQLite (EF Core, WAL mode) |
| ADR-0007 | Q7 | MVP includes: screen view/control, chat, file transfer, clipboard, remote shell |
| ADR-0008 | Q8 | Authentication: local accounts + TOTP 2FA (no OIDC/LDAP for now) |
| ADR-0009 | Q9 | No code-signing certificate yet; develop unsigned, obtain one (e.g. Azure Trusted Signing) before production |
| ADR-0010 | Q10 | Server deployment: Docker / Compose |
| ADR-0011 | Q11 | Linux GUI: X11 **and** Wayland in the first Linux release |
| ADR-0012 | Q12 | Android: accept OS limitations (consent per session, Accessibility Service), native Kotlin app, APK download from own server |
| ADR-0013 | Q13 | Permanent devices organized in groups; Users get access per group, Admins see everything |
| ADR-0014 | Q14 | Consent: ad-hoc always requires approval + visible banner; permanent devices configurable per group (ask / notify / silent) |
| ADR-0015 | Q15–Q16, Q19, Q21 | Planned features: session recording, end-to-end encryption, agent auto-update (signed), e-mail notification on IP bans |
| ADR-0016 | Q17 | Public GitHub repository + GitHub Actions |
| ADR-0017–0019 | – | Protobuf; E2E + recording; ad-hoc client config via file name |
| ADR-0020 | – | Blazor Web App (static SSR + Interactive Server) for the UI; Visual Studio 2026 compatible |
| – | Q18 | Scale: up to 50 concurrent sessions and 1000 permanent devices per server; confirmed by the owner 2026-12-16. The load test (PR #127) covers the 50 concurrent sessions; the 1000 devices are a capacity assumption, not a tested result |
| – | Q21 | IP ban thresholds: 5 failures within 10 min → banned for 7 days, all values configurable (the e-mail notification is part of ADR-0015); confirmed by the owner 2026-12-16 |
| ADR-0032 | Q22 | Native viewer for Windows and Linux (Avalonia), started from the browser; no macOS for now; confirmed 2026-12-16 |
| ADR-0031 | Q23 | Recordings on the server volume, 30 days retention (configurable), watched by Admins only; confirmed 2026-12-16 – the legal basis (GDPR, works council) is the operator's |
| ADR-0035 | – | History retention: audit entries, ended sessions and expired IP bans are deleted after 90 days by default (`Mkits:History:RetentionDays`, 0 = keep forever); the deletion is recorded in the audit chain so the integrity check still passes; default decided by the owner 2026-12-21 |
| ADR-0036 | – | Update health check: a new agent build must connect to the server within three minutes, otherwise the previous version is restored (Windows and Linux) and the build is skipped for a day; decided by the owner 2026-12-22 |
| ADR-0037 | – | Server update check: the server asks the GitHub release feed once a day and e-mails the Admins about a newer release (once per release, version only sent); on by default, can be turned off; decided by the owner 2026-12-24 |
| ADR-0038 | – | Admin recovery as a server command (`recover-admin`), no web route; audited and announced to all Admins by e-mail |

---

## 5. Roadmap / task list

Legend: `[ ]` open · `[~]` in progress · `[x]` done.
Milestones: **M1** = Windows ad-hoc support via browser (MVP) · **M2** = permanent connections · **M3** = Linux · **M4** = Android · **M5** = native viewer, recording, hardening.

### Phase 0 – Clarification & decisions
- [x] 0.1 Read `_system_prompt.md`, derive requirements
- [x] 0.2 Create this work file
- [x] 0.3 Answers to Q1–Q17
- [~] 0.4 Confirm Q18, Q20–Q23 – Q18, Q21–Q23 confirmed by the owner (2026-12-16); Q20 open: the production domain (branding itself is configurable, ADR-0034)
- [x] 0.5 Write ADR files under `docs/adr/`

### Phase 1 – Repository foundation
- [x] 1.1 Public GitHub repo, branch strategy (main + feature branches, PRs), `.gitignore`, `.editorconfig`
- [x] 1.2 `LICENSE` (AGPL-3.0), license headers, `THIRD-PARTY-NOTICES.md`
- [x] 1.3 `README.md`, `AGENTS.md` + `CLAUDE.md` (AI agent instructions), `CONTRIBUTING.md`, `SECURITY.md` (vulnerability disclosure – important for a public remote-access tool)
- [x] 1.4 .NET solution + folder structure: `src/Common`, `src/Server`, `src/Agent/{Core,Windows,Linux}`, `src/Viewer/{web,desktop}`, `android/`, `docs/`, `deploy/`, `tests/`
- [x] 1.5 Coding conventions, analyzers, `dotnet format`, `Directory.Build.props`, central package management
- [x] 1.6 GitHub Actions: build + test (Ubuntu, Windows), format check, CodeQL, Dependabot, Docker image build
- [ ] 1.7 Repository settings on GitHub (owner): branch protection for `main`, private vulnerability reporting, secret scanning + push protection

### Phase 2 – Architecture & protocol specification
- [x] 2.1 `docs/architecture.md` (components, responsibilities, data flow)
- [x] 2.2 Wire protocol spec: framing over WSS, channels (video, input, clipboard, file, chat, shell, control), versioning, Protobuf schema
- [x] 2.3 Session lifecycle spec: code generation/expiry, join, consent, banner, end
- [x] 2.4 Security concept: threat model, tokens, agent identity/enrollment, E2E key exchange, recording vs. E2E, update signing
- [x] 2.5 Data model: users, roles, TOTP, sessions, devices, groups, permissions, bans, audit, recordings

### Phase 3 – Server core
- [x] 3.6 Security headers (CSP, frame/sniff/referrer policies), no `Server` header
- [x] 3.1 ASP.NET Core host, validated configuration (appsettings + env), health endpoint incl. data directory check (logging: built-in console logging for now; Serilog not needed yet)
- [x] 3.2 EF Core + SQLite → done in 4.0
- [x] 3.3 Forwarded headers / trusted proxies, configurable ports
- [x] 3.4 Localization de/en (resource files, per-user UI culture, browser fallback)
- [x] 3.5 `Dockerfile`, `docker-compose.yml` (server + optional nginx), volumes, sample nginx config (TLS, WebSocket upgrade, timeouts)

### Phase 4 – Identity & security
- [x] 4.0 EF Core + SQLite (WAL), first migration, automatic migration at startup (migrations via `ef-migration.yml`, see docs/development.md)
- [x] 4.0a First-run setup token + `/setup` page (docs/security-concept.md §4)
- [x] 4.1 User management: Identity model, roles, password policy, lockout, admin UI (`/admin/users`, self-/last-admin protection)
- [x] 4.2 Login/logout, cookie security (`__Host-`, SameSite=Strict), CSRF, TOTP 2FA (QR, recovery codes, mandatory for Admins), profile + language
- [x] 4.3 IP Ban Service: fail counter, 7-day ban, CIDR allow/deny lists (config + DB), middleware, admin UI (`/admin/ip-bans`), SMTP notification (throttled, localized)
- [x] 4.4 Rate limiting: nginx limits for auth/setup/code endpoints; failures of codes, tokens, signatures and logins count towards IP bans; in-app limits per client network (`Mkits:RateLimits`: auth submissions, WebSocket connection attempts; loopback and allow list exempt)
- [x] 4.5 Audit log: hash-chained store + verification, admin UI (`/admin/audit`, filter, paging, integrity check); events are added by each feature; CSV export of the filtered log (`/admin/audit/export.csv`, formula-safe, audited as `audit.exported`)

### Phase 5 – Session broker & relay
- [x] 5.1 Session codes (supporter-created, expiry, single use) – `Features/Sessions`, page `/sessions`, protobuf code generation in Common
- [x] 5.2 WebSocket endpoints for agents and viewers, authentication – `Features/Relay` (`/ws/agent`, `/ws/viewer`, ad-hoc code, viewer ticket, resume token)
- [x] 5.3 Relay routing per channel, backpressure, reconnect – grace period 60 s, heartbeat 30/90 s, video drop at 4 MiB, disconnect at 16 MiB
- [x] 5.4 Consent flow + session banner – server side (request per viewer, timeout, deny); consent dialogs and session banners in the Windows/Linux agents (Phases 8/10/11)
- [x] 5.5 E2E encryption handshake (agent ↔ viewer), fingerprint display – crypto library `Common/Crypto` (ECDH P-256, HKDF, AES-256-GCM, replay protection, security code); relay forwards `KeyExchange`; security code shown in agents and viewer, device-signed keys verified by the viewer

### Phase 6 – Web UI
- [x] 6.1 Customer portal: code entry → client download (OS detection), Guest session start – portal + download with code/host in the file name (`Features/Downloads`); the downloaded client starts the session (Windows EXE, Linux AppImage)
- [x] 6.2 Supporter area: create ad-hoc session, session list, join – `/sessions` (create/list/revoke/open), viewer page `/sessions/{id}/view`
- [x] 6.3 Admin area: users, roles, settings, SMTP, IP bans, audit log (Phase 4)
- [x] 6.4 i18n de/en for all texts, AGPL source link in footer

### Phase 7 – Agent core (C#, shared Windows/Linux)
- [x] 7.1 Connection management (WSS, reconnect, heartbeat), protocol, E2E crypto – `AgentSession` (handshake, code/resume auth, consent callback, key exchange per viewer, encrypted dispatch, reconnect) done, tested end-to-end against the relay
- [x] 7.2 Configuration, logging, ad-hoc vs. permanent mode – ad-hoc (`AgentSession`) and permanent (`DeviceAgent`) modes; `agent.json` per platform (server, token until enrollment, optional `LogLevel`, kept on reinstall); core logging through `ILogger` (connection failures with their reason, enrollment, sessions, supporters with permissions, consent, dropped payloads at Debug) into the platform sinks (Windows `agent.log`, Linux journal) via `LineLoggerProvider`
- [x] 7.3 Abstractions: capture → encode → send, input, clipboard, file system, shell (PTY / ConPTY) – `IScreenSource`, `IInputInjector`, `IClipboard`, `IChatPresenter`, `IFileTransferUi`, `IShellHost` done
- [x] 7.4 Chat, file transfer, clipboard, remote shell implementations – `ScreenStreamer` (flow control, change detection, per-viewer fps/monitor), `InputHandler` (coordinate mapping, stuck-key release), `ClipboardHandler`, `ChatHandler`, `FileTransferHandler` (consent per file, sanitized names, in-order chunks, SHA-256, no overwrite), `ShellHandler` (platform-defined shells only, ≤ 3 per viewer, closed when the viewer leaves) done

### Phase 8 – Windows agent
- [x] 8.1 Screen capture (DXGI Desktop Duplication, multi-monitor, GDI fallback) – `DesktopScreenSource`: DXGI Desktop Duplication per monitor (matched by device name, recreated after desktop switches), GDI fallback (RDP, rotated monitors, unsupported drivers; DXGI retried after 10 s), one shared BGRX frame per monitor for JPEG and H.264; helpers are per-monitor DPI aware
- [x] 8.2 H.264 encoding (Media Foundation hardware / OpenH264), JPEG fallback – JPEG done; 8.2a (ADR-0027): codec negotiation (`QualitySettings.codecs`), per-viewer stream encoders in the screen source (`CaptureStream`), keyframe rules; 8.2b: Media Foundation software H.264 encoder in the screen source; 8.2c: H.264 through the SYSTEM helper (UAC, lock screen, permanent agent) – pipe requests `StreamCodecs`/`CaptureStream`/`ReleaseStream`, ≤ 8 streams per helper, streams released on the old side when the session switches between own capture and helper (Linux still sends JPEG – see 11.6)
- [x] 8.3 Input injection (SendInput, keyboard layouts, special keys) – SendInput with scan codes (layout-independent), Unicode text, Win/Alt+Tab/PrintScreen; Ctrl+Alt+Del via SendSAS from the service (8.4)
- [x] 8.4 Service (LocalSystem) + session helper, secure desktop / UAC, Ctrl+Alt+Del (SendSAS), session switching – elevated ad-hoc mode (ADR-0021): temporary service, SYSTEM helper following the input desktop, SendSAS, helper restart on console switch; permanent service `MKITSAgent` (Phase 10, ADR-0022)
- [x] 8.5 Remote shell via ConPTY (PowerShell / cmd), optionally elevated – ConPTY with user rights (`ConPtyShellHost`); elevated shells (ADR-0028): ad-hoc through the SYSTEM helper while administrator mode is on (pipe handles duplicated into the client), installed agent in the service (`ElevatedShellRouter`); pseudo console closed when the shell exits, so the viewer gets the exit code; administrator shells need the separate permission *admin shell* (`shell_admin`, ADR-0029)
- [x] 8.6 Ad-hoc portable EXE (code from file name or prompt, "restart elevated") – single-file EXE (CI artifact), file name / dialog, WinForms UI (consent, status, security code, chat, end) done; "restart elevated" done (ADR-0021)

### Phase 9 – Browser viewer
- [x] 9.1 Canvas + WebCodecs H.264 decoder, fallback – canvas with JPEG (flow-control acks, letterbox-aware scaling); 9.1b: WebCodecs H.264 (announced only if the browser supports it, gap/decoder-error → keyframe request, deltas dropped until the next keyframe)
- [x] 9.2 Mouse/keyboard mapping, special key toolbar – pointer (throttled moves, buttons, wheel), physical keys (`KeyboardEvent.code`), Ctrl+Alt+Del / Win / Alt+Tab
- [x] 9.3 Multi-monitor, scaling, quality settings – monitor selection, fit-to-window or 1:1 (scrolling), quality presets (low bandwidth 10 fps / balanced 15 fps / best 30 fps + higher image quality), remembered per browser
- [x] 9.4 Chat, file transfer, clipboard, terminal (xterm.js) – chat, clipboard (buttons, browser permission) file transfer both ways (incremental SHA-256) and terminal (xterm.js, several shells) done
- [x] 9.5 E2E crypto via WebCrypto – `src/Viewer/web/src/crypto.ts`, byte-compatible with C# (shared test vector `proto/testvectors/e2e-v0.json`)

**→ M1: Windows ad-hoc remote support end-to-end (portal → download → consent → control + chat/file/clipboard/shell)**

### Phase 10 – Permanent connections (Admin)
- [x] 10.1 Device registry, groups, per-group permissions for Users, online status, metadata – 10A-1: data model, DeviceService (groups, permissions, hashed enrollment tokens, enrollment, ECDSA device authentication), admin page `/admin/devices`; 10A-2: enrollment and device-key authentication on the relay, online presence, supporter page `/devices`
- [x] 10.2 Deployment per group – decided without MSI (ADR-0024): the EXE with `--install` is deployed via Intune (Win32 app) or GPO startup script; documented in the admin guides
- [x] 10.3 Unattended access incl. reboot/reconnect, consent policy per group (ask / notify / silent) – server side done in 10A-2 (permanent sessions on the presence connection, rebind after reconnect, policies, per-channel permission enforcement); 10A-3: agent-core permanent mode (`DeviceAgent`: enrollment, protected identity store, idle presence, sessions over the presence connection, reconnect with backoff), agent-side permission checks, signed key exchange verified by the browser viewer; 10B-1: Windows service `MKITSAgent` (install/uninstall, DPAPI identity, on-demand SYSTEM helper, WTSSendMessage consent/notice, ADR-0022); 10B-2: session window in the logged-on user's session (chat, files, clipboard, shell with the user's rights; consent dialog) via the agent-core bridge
- [~] 10.4 Signed agent auto-update – mechanism done (ADR-0023: release-key-signed manifest, build number, server endpoints, Windows updater with rollback); active once the release key is set up (docs/development.md)

**→ M2: permanent Windows devices**

### Phase 11 – Linux agent (Debian/Ubuntu)
- [x] 11.1 X11 capture/input – 11A: `XGetImage` per XRandR monitor + libjpeg-turbo, XTest input (evdev keycodes, Unicode text via spare keycode), quiet X error handler; terminal ad-hoc client; tests under Xvfb in CI; graphical client (Avalonia, 11B). XShm/XDamage optimisation: see 11.6
- [x] 11.2 Wayland via xdg-desktop-portal (ScreenCast + RemoteDesktop, PipeWire); GNOME and KDE; unattended via portal restore tokens / gnome-remote-desktop – limits documented. 11G (ADR-0026): ad-hoc client on Wayland – portal session over D-Bus (Tmds.DBus.Protocol), PipeWire capture via P/Invoke, portal input; tests with a fake portal and a private PipeWire. 11H: installed agent on Wayland – portal in the session window process (restore token in `~/.local/state/mkits-agent`), service forwards video/display/input for Wayland sessions (`SwitchableHandler` keeps its X11 handlers idle)
- [x] 11.3 Login screen (GDM/LightDM/SDDM) access where possible – 11I: X11 login screens (logind class `greeter`) when nobody is logged on; Wayland greeters (GDM default) not possible (no portal) – documented
- [x] 11.4 Remote shell (PTY) – PTY via `posix_openpt` + `posix_spawn` + `setsid --ctty` (job control, window size, exit code); ad-hoc client: user's rights; installed agent: root in the service (ADR-0025)
- [x] 11.5 systemd unit, `.deb` packages (amd64, arm64) – 11C: installed agent (ADR-0025): root service with logind/Xauthority lookup of the user's X display (survives logout via `XSetIOErrorExitHandler`), session window via `runuser` + stdio bridge, `--install`/`--uninstall`, `.deb` (amd64) with systemd unit, CI job installs, configures and removes the package. 11D: `.deb` bundled in the server image, Admin download + Linux install command next to the enrollment token, guides (EN/DE). 11E: Linux auto-update (signed `.deb`, channel `linux-x64-deb`, installed via `systemd-run` + apt). 11F: arm64 AppImage and `.deb` (cross-built in the image, native CI jobs and Linux tests on arm64 runners), update channel `linux-arm64-deb`
- [x] 11.6 (after the first release) Linux H.264 encoder (royalty-free/OS-provided, ADR-0027) and XShm/XDamage capture – H.264 (ADR-0030: the system's GStreamer, `x264enc` or `openh264enc`, per viewer for X11 and Wayland, JPEG without it); MIT-SHM capture on X11 with `XGetImage` fallback. XDamage left out for now: an idle screen costs tiny H.264 frames, and identical JPEGs are already skipped by the streamer

**→ M3: Linux**

### Phase 12 – Android agent (Kotlin, 10+)
- [x] 12.1 App skeleton, foreground service, server connection, shared protocol – ADR-0033; step 1: Gradle project `android/` (`core` on the JVM: generated protocol, E2E crypto checked against the shared test vector, OkHttp transport, `AgentSession` with consent, keys per supporter, chat; `app`: code entry, consent dialog, foreground service, EN/DE), CI job *Android agent*; step 2: reconnect with the one-time resume token (55 s window, backoff), customer can end while reconnecting
- [x] 12.2 MediaProjection + MediaCodec H.264 – step 1: screen sharing after the consent and Android's capture dialog (whole screen), MediaProjection → `ImageReader` → JPEG, `ScreenStreamer` in `core` with flow control, rotation, re-share after a stop; step 2: H.264 via MediaCodec (codec negotiation per ADR-0027 in `core`, one encoder per supporter fed through its input surface, ≤ 2 streams, JPEG otherwise)
- [x] 12.3 Input via AccessibilityService – `TouchInputHandler` in `core` (left button = finger: one stroke per press with its real timing, injected on release; right/back = Back, middle = Home, wheel = swipe, typed characters and Ctrl+A/C/X/V into the focused text field, Win/Alt+Tab/PrintScreen = Home/Recents/screenshot); `ControlService` (accessibility service the customer enables in Android's settings, gestures + text actions only, inactive outside a session)
- [x] 12.4 Consent UI, permission onboarding, chat/file/clipboard – consent dialog and chat (12.1), screen and control onboarding (12.2/12.3: capture dialog, *Share screen*, *Enable remote control* with the restricted-settings hint); files both ways (`FileTransferHandler` in `core` with the shared T14 rules, question per incoming file with a 2-minute limit, received files published to *Downloads/MKITS Support* only after the checksum, *Send file* through Android's picker), clipboard (supporter → phone always, phone → supporter only with *Send clipboard*, since Android allows reading it only in front)
- [ ] 12.5 Signed APK, download from own server – postponed by the owner (APK signing key later); until then the debug APK is a CI artifact (`MKITS-Support-android`). The server already offers `agents/android/MKITS-Support.apk` on the portal when the file is present

**→ M4: Android**

### Phase 13 – Native viewer & extended features
- [x] 13.1 Native viewer (C#, Avalonia), same protocol as browser viewer – ADR-0032 (started from the browser with a one-time `mkits-viewer://` link, Windows + Linux); step 1: launch link (`/sessions/{id}/app`, `ViewerLaunchLink`), WebSocket transport moved to Common, `Viewer.Core` (`ViewerSession`: ticket handshake, key exchange with the device-signature check, encrypted payloads) with end-to-end tests against the real agent core; step 2: the Avalonia app `mkits-viewer` (link handler registered per user, trust prompt per server, JPEG screen, mouse/keyboard, monitors, quality, special keys, chat) and *Desktop viewer* buttons in the session and device lists; step 3: clipboard and file transfer in the app (file rules shared with the agents in `Common/Files/TransferFiles`); step 4: packaging – Windows single-file EXE and AppImages (x86_64, arm64) bundled in the server image, downloads for supporters on the *Sessions* page, release assets, CI smoke tests, supporter guide EN/DE
- [x] 13.2 Session recording (per ADR from 2.4), retention, playback in web UI – ADR-0031; step 1 done: protocol (`RecordingData`, `recording.proto`, protocol 0.4) and `RecordingCrypto`; step 2a: server keys (`/data/keys/recording`), storage of the agents' chunks, retention, ad-hoc policy (`Mkits:Recording`), `RECORDING_UNSUPPORTED`. step 3: agents record (`SessionRecorder`, capability `recording.v0`, consent text and banner in both agents EN/DE). step 4: Admin list and player (`/admin/recordings`, stills served one by one, viewing and deletion audited); step 2b: policy per device group and `Optional` (supporter decides; ad-hoc checkbox, *Connect and record*), `SupportSessions.Recorded`, devices without `recording.v0` refused for recorded sessions
- [~] 13.3 Further hardening based on security review – follow-up review of everything added since the first review (`docs/security-review.md`, F5–F7: recording budget over restarts, viewer tickets per user, log flooding; F8/F9 Android review; F10 stale consent questions, review up to PR #142)

**→ M5**

### Phase 14 – Deployment & operations
- [x] 14.1 Published Docker image (GHCR), versioned tags (workflow `publish.yml`; `edge` from main, semver from tags)
- [x] 14.2 Installation guide (Ubuntu 26.04 + Docker + nginx + Let's Encrypt), backup/restore, upgrade procedure – `docs/guides/{en,de}/installation.md` (extend with each feature)
- [x] 14.3 Monitoring/metrics, log rotation – `/health`; Prometheus endpoint `/metrics` (off by default; loopback/allowed networks/bearer token; sessions, devices, relay connections and traffic, dropped frames, failures, bans, .NET runtime – own exporter, no extra dependency); Docker log rotation (5 × 20 MB), agent logs (Windows rotating file, Linux journal); admin guide *Monitoring*

### Phase 15 – Quality & security assurance
- [x] 15.1 Unit + integration tests per module – xUnit per project (server incl. relay/agent end-to-end against the test server, agent core, Windows, Linux incl. Xvfb/PipeWire/portal), vitest for the browser viewer; run on every PR (Ubuntu, Windows, arm64)
- [x] 15.2 End-to-end tests (Playwright for web UI, agent ↔ server) – Playwright against the published server in CI (`tests/e2e`: first-run setup, mandatory 2FA, sessions, portal code entry, viewer, admin pages, headers, language); agent ↔ server ↔ viewer end to end in `Server.Tests` (real WebSocket clients: relay, consent, E2E crypto, files, shells, devices)
- [~] 15.3 Security review (OWASP ASVS, dependency audit, pen test portal/relay/E2E) – code-level review along ASVS done (`docs/security-review.md`: no high/critical findings; Actions pinned to SHAs, nginx connection limit for agent fleets); external penetration test open
- [~] 15.4 Test matrix: Windows 10/11, Server 2016–2025, Debian 12/13, Ubuntu LTS (X11 + Wayland), Android 10–16 – checklist and result matrix for release candidates in `docs/guides/{en,de}/release-test.md`; the tests on real computers are the owner's

### Phase 16 – Documentation & release
- [x] 16.1 User docs (de/en): installation and administration guides (feature status, permissions incl. *Admin shell*, settings, monitoring), supporter guide (sessions, viewer tools, devices, troubleshooting) and customer guide (`docs/guides/{en,de}/`)
- [x] 16.2 Developer/agent docs: architecture, module READMEs, ADRs, how-to-extend – `docs/architecture.md` brought to the implemented state (server/agent folders, Windows and Linux process models), `docs/extending.md` (recipes), READMEs for server and common; 30 ADRs (0000–0029); `AGENTS.md`, development and coding guidelines
- [x] 16.3 Release process (SemVer), changelog, signed release artifacts – `docs/releasing.md`: one suite version (`VersionPrefix`, `-dev` on `main`), tag `vX.Y.Z` (checked against the version, release key required) → image `X.Y.Z`/`X.Y`/`latest` with signed agent updates, GitHub release with the clients copied from the image, `SHA256SUMS`, build provenance attestations (image and files), notes from `CHANGELOG.md`; pre-releases `-rc.N`. First final tag after the owner's one-time setup (release key, tag ruleset); release candidates can be tagged before it (their agents do not update themselves)

---

## 6. Known risks & constraints

- **Android unattended access** is restricted by the OS (consent per session, Accessibility Service). Accepted (ADR-0012).
- **Wayland** capture depends on desktop environment and portal; fully unattended access is not guaranteed on all distributions. X11 + Wayland in one release increases the Linux effort significantly (ADR-0011).
- **E2E encryption vs. server-side recording** conflict – needs a dedicated design decision (task 2.4).
- **SmartScreen / antivirus** flag unsigned remote tools; a code-signing certificate is mandatory before production (ADR-0009).
- **Public repository** of a remote-access tool: no secrets in the repo, `SECURITY.md`, careful handling of reported vulnerabilities; scammers abuse remote tools → strong consent UI and visible banners.
- **Relay-only** costs server bandwidth (~1–5 Mbit/s per active session).
- **SQLite** is fine for the expected scale (Q18); revisit if load grows.
- **AGPL-3.0**: all dependencies must be compatible (e.g. OpenH264 BSD, Avalonia MIT, xterm.js MIT).

---

## 7. Change log of this file

| Date | Change |
|---|---|
| 2026-10-17 | Initial version: requirements, draft architecture, open questions Q1–Q21, roadmap |
| 2026-10-17 | Answers Q1–Q17 recorded as ADR-0001…0016; architecture and roadmap updated (SQLite, Docker, both viewers, Wayland in v1, E2E, recording, public GitHub); new questions Q22–Q23 |
| 2026-10-17 | Phase 1 done: solution skeleton (Common, Server, Agent.Core/Windows/Linux, tests), build rules, CI, docs, ADR files. Replaced the repository's initial GPL-3.0 `LICENSE` with AGPL-3.0. Project `Shared` named `Common` (CA1716: `Shared` is a VB keyword). |
| 2026-10-17 | Phase 2 done (architecture, protocol + proto schema, session lifecycle, security concept, data model, ADR-0017…0019). Phase 3 infrastructure (options, trusted proxies, data directory, Data Protection, security headers, localization). Compose/nginx templates, GHCR publish workflow, installation + administration guides EN/DE. |
| 2026-10-18 | Phase 4A: SQLite/EF Core with Identity, hash-chained audit log, IP ban service + middleware, EF migration workflow, docs/development.md. CI now also runs for stacked PRs. |
| 2026-10-18 | Phase 4B: Blazor UI (ADR-0020) with setup token, login, TOTP, recovery codes, profile/language, user administration; nginx header inheritance bug fixed (X-Forwarded-For was lost in locations); .vsconfig for Visual Studio 2026. |
| 2026-10-19 | PRs #7–#9 merged. Phase 4C: admin pages for IP bans/lists, audit log viewer with integrity check, settings page with SMTP test mail, throttled localized admin notifications (MailKit). |
| 2026-10-19 | PR #10 merged (MailKit 4.16.0, patched System.Security.Cryptography.Pkcs pinned transitively). Phase 5A: C# code generation from `proto/` (Google.Protobuf), `FrameCodec`, session codes (hashed, single use, limits, expiry), viewer tickets, supporter page `/sessions`. |
| 2026-10-19 | Phase 5B: WebSocket relay (`/ws/agent`, `/ws/viewer`), handshake + authentication, session broker with consent per viewer, suspend/resume (resume token, protocol 0.2), heartbeat, timeouts, backpressure, routing rules. |
| 2026-10-19 | Phase 5C: E2E session crypto in Common (`SessionCrypto`, `SessionCipher`, security code) with tests. |
| 2026-10-20 | PR #11 merged. Phase 6A: customer portal on the start page (code check with IP-ban counting, OS detection, POST download with `MKITS-Support_<host>[+port]_<code>` file name, `AdHocClientFileName` in Common), client catalog in `/data/agents`, settings section, guides. |
| 2026-10-20 | Phase 7A: agent core `AgentSession` + UI/channel-handler contracts, `PayloadChannels` in Common; end-to-end tests agent ↔ relay ↔ viewer with real crypto. |
| 2026-10-20 | PRs #13–#15 merged. Phase 7B: agent feature handlers (screen streaming, input, clipboard, chat) with platform abstractions and viewer lifecycle hooks; new test project Agent.Core.Tests. |
| 2026-10-20 | Phase 8A: Windows portable client – WinForms UI (consent, status, supporters, security code, chat, end), GDI/JPEG capture, SendInput (scan codes, Unicode), clipboard; `ScanCodes` in Agent.Core; CI publishes the unsigned EXE as artifact. |
| 2026-10-20 | PR #16 merged. Phase 9A: browser viewer (TypeScript, Protobuf-ES, WebCrypto) with viewer page `/sessions/{id}/view` (one-time ticket, no inline script), screen/input/chat/clipboard/special keys; shared E2E test vector checked by C# and TypeScript; server re-announces ACTIVE after an agent resume (viewers re-key); CI and Docker build the viewer bundle. |
| 2026-10-21 | PRs #17/#18 merged. Phase 7C: file transfer both ways – agent core handler (T14 rules), Windows UI (confirm dialog, *Send file*), viewer (accept/decline, upload, download) with incremental SHA-256. |
| 2026-10-21 | Phase 7D: remote shell – `ShellHandler` (agent core), ConPTY PowerShell/cmd (Windows), xterm.js terminals in the viewer; per-endpoint CSP override for the viewer page (inline styles for xterm only). |
| 2026-10-21 | PR #20 merged. Phase 8B: elevated ad-hoc mode on Windows (ADR-0021) – UAC → temporary LocalSystem service → SYSTEM helper on the input desktop (secure desktop, lock screen, Ctrl+Alt+Del); client keeps the connection and forwards capture/input over a protected pipe; self-removal. |
| 2026-10-21 | PR #21 merged. Phase 10A-1: permanent devices – data model (DeviceGroups, GroupAccess, Devices, EnrollmentTokens; migration AddDevices), `DeviceService` (groups, per-group permissions, hashed single-display enrollment tokens with atomic use counting, enrollment with P-256 key validation, ECDSA device authentication over the handshake nonce), admin page `/admin/devices`, audit events `group.*`, `enrollment_token.*`, `device.*`. |
| 2026-10-21 | PR #22 (10A-1) merged. Phase 10A-2 (PR #23): permanent devices on the relay – enrollment and ECDSA device authentication, idle presence (connection outlives sessions), `DeviceSessionLauncher` (create or join a device session), consent policies ask/notify/silent, per-viewer channel permissions enforced by the relay, device disable/remove ends sessions and disconnects; protocol 0.3 (`ViewerJoined.permissions`); supporter page `/devices`. |
| 2026-10-21 | PR #23 (10A-2) merged. Phase 10A-3 (PR #24): agent core permanent mode – `SessionEngine` (shared by ad-hoc and permanent agents, viewer permissions enforced on the agent too), `DeviceAgent` (enrollment, device-key authentication, idle presence, backoff, pending approval polling), `DeviceIdentity` + `FileDeviceIdentityStore`; `ChannelPermissions` in Common (single mapping for relay and agent); permanent agents sign their ephemeral key and the browser viewer verifies it against the enrolled device key; end-to-end tests with the real agent. |
| 2026-10-21 | PR #24 (10A-3) merged. Phase 10B-1 (PR #25): permanent Windows agent – same EXE with `--install`/`--uninstall`, service `MKITSAgent` running `DeviceAgent`, DPAPI-protected identity and token in a SYSTEM/Administrators-only folder, on-demand SYSTEM helper for screen/input/Ctrl+Alt+Del (shared with ADR-0021), consent/notice via `WTSSendMessage`, admin download `MKITS-Agent.exe` and install command next to new tokens, ADR-0022, admin guides updated. |
| 2026-10-24 | Phase 10B-2 (PR #30): split permanent agent – `UserSessionBridge`/`BridgeClient` in the agent core (service keeps connection and keys; user-session process runs chat/clipboard/files/shell with the user's rights, only those channels pass), Windows session window started with the console user's token over a protected pipe, consent dialog in the user session with `WTSSendMessage` fallback. |
| 2026-10-24 | PRs #26–#30 merged. The server image bundles the Windows client/agent of the same version (`/app/agents`, `/data/agents` takes precedence); CI smoke test checks it; installation guides updated. |
| 2026-10-24 | PR #31 merged (Windows client bundled in the image). Phase 10.4 (PR #32): signed agent auto-update – `UpdateManifest`/`AgentUpdateClient` in the agent core, `ProductInfo.BuildNumber`/`AgentUpdatePublicKey`, update signer tool, signing in the image build via BuildKit secret, `/api/agent-updates/{platform}`, Windows `AgentUpdater` (`--apply-update` with rollback), ADR-0023. |
| 2026-10-25 | PR #32 merged. 10.2 decided: no MSI (WiX v6 maintenance fee), EXE deployment via Intune/GPO documented (ADR-0024). Next: Phase 11 Linux agent. |
| 2026-10-25 | Phase 11A (PR #34): Linux agent platform layer – X11 capture (XRandR monitors, `XGetImage`, libjpeg-turbo), XTest input, PTY shell, terminal ad-hoc client (EN/DE), Linux test project running Xvfb in CI. |
| 2026-10-25 | PRs #33/#34 merged. Phase 11B (PR #35): graphical Linux ad-hoc client (Avalonia 11.3, code-only UI: session window, consent/file dialogs, connect window; clipboard, files, chat, shell), AppImage build (self-contained folder + bundled libjpeg-turbo), CI job with Xvfb smoke test, AppImage bundled in the server image. |
| 2026-10-25 | PR #35 merged. Phase 11C (PR #36): installed Linux agent (ADR-0025) – systemd service as root, X display of the logged-on user via logind + Xauthority cookie, session window in the user session over a stdio bridge, root shell, `.deb` package with systemd unit, CI job installing, configuring and removing the package. |
| 2026-10-25 | PR #36 merged. Phase 11D (PR #37): Linux agent package in the server image (`agents/linux-x64/mkits-agent_amd64.deb`), Admin download `/admin/downloads/linux-agent` and install commands next to the enrollment token (EN/DE), admin and installation guides. |
| 2026-10-25 | PR #37 merged. Phase 11E (PR #38): Linux agent auto-update – update channels on the server (`windows-x64`, `linux-x64-deb`), signed Debian package in the image, service installs verified packages in a transient systemd unit. |
| 2026-10-26 | PR #38 merged. Phase 11F (PR #39): arm64 – AppImage and `.deb` for 64-bit ARM (`TARGET_ARCH=arm64`), cross-built in the server image, CI builds/smoke-tests/installs natively on arm64 runners and runs the Linux agent tests there; Admin download and update channel `linux-arm64-deb`. |
| 2026-10-27 | PR #39 merged. Phase 11G (PR #40): Wayland for the Linux ad-hoc client (ADR-0026) – xdg-desktop-portal RemoteDesktop/ScreenCast session (D-Bus), PipeWire frames (libpipewire P/Invoke, SPA POD built by hand), portal input; CI runs a fake portal and a private PipeWire with a GStreamer test source. |
| 2026-11-01 | PR #40 merged. Phase 11H (PR #48): installed Linux agent on Wayland – the session window opens the portal (persistent, restore token) and streams screen/input; the service forwards those channels for Wayland sessions (ADR-0026 extended). |
| 2026-11-02 | PRs #41/#46/#47/#48 merged. Phase 11I (PR #52): Linux login screen – the installed agent shows and controls an X11 login screen (LightDM, SDDM, GDM on X11) when nobody is logged on; Wayland login screens documented as not possible. Phase 11 complete. |
| 2026-11-02 | PR #52 merged. Phase 8.2a (PR #53): video codec negotiation and per-viewer streams (ADR-0027) – groundwork for H.264, JPEG unchanged. |
| 2026-11-02 | PR #53 merged. Phase 9.1b (PR #54): browser viewer decodes H.264 with WebCodecs (ADR-0027), JPEG fallback. |
| 2026-11-02 | Phase 8.2b (PR #55, merged into the #54 branch, lands with #54): Windows agent encodes H.264 with the Media Foundation software encoder (BGRX → NV12, per-viewer encoder). |
| 2026-11-02 | PRs #54/#55 merged. Phase 8.1 (PR #56): DXGI Desktop Duplication with GDI fallback (`DesktopScreenSource`, `Platform/Capture`), helpers per-monitor DPI aware. |
| 2026-11-03 | PR #56 merged. Phase 8.2c (PR #57): H.264 through the SYSTEM helper (elevated ad-hoc mode, permanent agent); request handling moved to `HelperRequestHandler` (testable). |
| 2026-11-03 | PR #57 merged. Phase 9.3 (PR #58): viewer quality presets and 1:1 view. |
| 2026-11-03 | PR #58 merged. Phase 8.5 (PR #59): elevated remote shell (ADR-0028) – viewer "Admin terminal", Windows helper/service, Linux service. |
| 2026-11-03 | PR #59 merged. ADR-0029 (PR #60): separate permission `shell_admin` for administrator shells (Windows elevated shells, all Linux service shells). |
| 2026-11-04 | PR #60 merged. Phase 7.2 (PR #61): agent logging (`ILogger` in the core, log level in `agent.json`). |
| 2026-11-07 | PR #64: fix a crash when a Windows shell exits while it is being closed (exit callback raced the handle disposal; found by CI). |
| 2026-11-07 | PR #64 merged. PR #62: in-app rate limits (4.4); WORKPLAN brought up to date (finished items closed, Linux H.264/XShm moved to 11.6). |
| 2026-11-07 | PR #62 merged. PR #63: security review (15.3, `docs/security-review.md`) – Actions pinned to commit SHAs, nginx WebSocket connection limit raised for agent fleets. |
| 2026-11-07 | PR #63 merged. Phase 15.2 (PR #67): Playwright end-to-end tests of the web UI in CI. |
| 2026-11-08 | PR #71: AppImage build tools pinned (appimagetool 1.9.1, runtime 20251108) with SHA-256 checks and download retries instead of the moving "continuous" builds. |
| 2026-11-08 | PR #71 merged. Phase 14.3 (PR #70): Prometheus metrics endpoint, monitoring section in the admin guide. |
| 2026-11-08 | PR #70 merged. Phase 16.1 (PR #72): supporter and customer guides (EN/DE), admin/installation guides updated; agent consent texts for the *Admin shell* permission. |
| 2026-11-08 | PR #72 merged. Phase 16.2 (PR #73): developer docs – architecture updated, `docs/extending.md`, server and common READMEs. |
| 2026-11-08 | PR #73 merged. Phase 16.3 (PR #74): release process – release tags in `publish.yml` (version check, GitHub release, SHA256SUMS, attestations), version suffix in the builds, `CHANGELOG.md`, `docs/releasing.md`. |
| 2026-12-05 | PR #74 merged. Maintenance (PR #86): MailKit 5 (MimeKit.Core, `SendRequest`), EF Core/Identity 10.0.15, CodeQL action 4.39.5; Dependabot groups for .NET servicing packages and the CodeQL action. |
| 2026-12-05 | PR #86 merged. Phase 4.5 (PR #87): audit log CSV export – streamed, oldest first, with hashes and user names, filters of the page, formula injection defused, the export itself audited. |
| 2026-12-05 | PR #87 merged. Phase 11.6 (PR #88): Linux H.264 through the system's GStreamer (ADR-0030) – X11 and Wayland sources, installed agent, `.deb` recommends the plug-ins; tests under Xvfb with x264enc. |
| 2026-12-05 | PR #88 merged. Phase 11.6 (PR #89): X11 capture through MIT-SHM (shared image per monitor, 0600 segment removed after attaching, `XGetImage` fallback after errors or for remote/other users' X servers). |
| 2026-12-05 | PR #89 merged. Phase 13.2 step 1 (PR #90): recording format and cryptography – ADR-0031, protocol 0.4 (`SessionAssigned.recording_key`, `RecordingData`, `recording.proto`), `RecordingCrypto` with tests. |
| 2026-12-05 | PR #90 merged. Phase 13.2 step 2a (PR #91): recording on the server – key store, chunk storage with framing checks and size limit, retention job, ad-hoc policy, capability check (`recording.v0`), audit events `recording.*`. |
| 2026-12-05 | PR #91 merged. Phase 13.2 step 3 (PR #97): agents record – `SessionRecorder` (stills of the primary monitor, chat, file offers, events; sealed and sent in order), capability `recording.v0`, consent text and banner (Windows, Linux GUI and console). |
| 2026-12-05 | PR #97 merged. Phase 13.2 step 4 (PR #98): recordings list and player for Admins – timeline decrypted on the server, stills by chunk position, `recording.viewed`/`recording.deleted` audited. |
| 2026-12-05 | PR #98 merged. Phase 13.2 step 2b (PR #101): recording policy per device group (Off/Optional/Required), optional ad-hoc recording chosen by the supporter, `SupportSessions.Recorded`; 13.2 done. |
| 2026-12-05 | PR #101 merged. Phase 13.1 step 1 (PR #102): native viewer core – ADR-0032, launch link `/sessions/{id}/app` → `mkits-viewer://open?…`, `FrameSocket` moved to Common, `DeviceSignatures`, `Viewer.Core` with `ViewerSession`, end-to-end tests with the real agent cores. |
| 2026-12-05 | PR #102 merged. Phase 13.1 step 2 (PR #103): desktop viewer app – Avalonia, `mkits-viewer://` handler per user (Windows HKCU, Linux desktop entry), trusted servers, screen/input/monitors/quality/special keys/chat; supporter name in the launch link; *Desktop viewer* buttons. |
| 2026-12-05 | PR #103 merged. Phase 13.1 step 3 (PR #104): clipboard and file transfer in the desktop viewer; `TransferFiles` in Common (name sanitizing, limits) used by agents and viewer. |
| 2026-12-05 | PR #104 merged. Phase 13.1 step 4 (PR #105): desktop viewer packaging – EXE and AppImages in the server image and releases, `/downloads/viewer/{platform}` for supporters, CI smoke tests, supporter guide; 13.1 done. |
| 2026-12-06 | PR #105 merged. Phase 13.3 (PR #106): follow-up security review of the features since PR #62 – recordings limited over agent restarts, viewer tickets per user, rejected recording chunks no longer flood the log. |
| 2026-12-06 | PR #106 merged. Phase 12.1 step 1 (PR #107): Android agent – ADR-0033, Gradle project with JVM-tested `core` (protocol from `/proto`, E2E crypto against the shared vector, `AgentSession`), app with code entry, consent, chat and foreground service, CI job. |
| 2026-12-07 | PR #107 merged. Phase 12.1 step 2 (PR #114): Android agent reconnects with the resume token after a lost connection; 12.1 done. |
| 2026-12-07 | PR #114 merged. Phase 12.2 step 1 (PR #116): Android agent shares the screen – MediaProjection after the consent and Android's capture dialog, JPEG stream with flow control (`ScreenStreamer`). |
| 2026-12-07 | PR #116 merged. Phase 12.2 step 2 (PR #117): Android agent streams H.264 (MediaCodec per supporter, keyframe by a new encoder, JPEG when no encoder is free); 12.2 done. |
| 2026-12-07 | PR #117 merged. Phase 12.3 (PR #118): Android agent takes input – mouse and keyboard become gestures, Back/Home/Recents and text edits through an accessibility service the customer enables. |
| 2026-12-09 | PRs #117/#118/#119 merged. Phase 15.4 (PR #121): checklist and result matrix for testing release candidates on real computers (EN/DE); feature status in the admin guide updated (desktop viewer and recording available). |
| 2026-12-09 | PR #121 merged. Phase 12.4 (PR #120): Android agent transfers files both ways (question per file, Downloads via MediaStore after the checksum, Android's picker) and the clipboard (sent by the customer on request). |
| 2026-12-11 | PRs #120/#122/#123/#124 merged (ASP.NET Core 10.0.16 for GHSA-47j5-f64q-w7xc; security review of the Android agent: ad-hoc agents enforce consent themselves, input pauses while the customer decides). Release process (PR #125): release candidates can be tagged before the agent update key exists – their agents do not update themselves; final releases still need the key. |
| 2026-12-12 | PR #125 merged. Q20 default (PR #126): branding from the configuration – organization name, logo (PNG/JPEG/WebP), accent color and portal text for the web UI and the customer portal, shown in the admin settings (ADR-0034). |
| 2026-12-12 | PRs #126/#127 merged (relay load test: 50 sessions with 32 KB frames). Error cases (PR #134): file transfers stop cleanly on a cancel after accepting and on connection loss or re-keying – in the browser and desktop viewer, the Windows/Linux agent and the Android agent. |
| 2026-12-13 | PRs #128–#134 merged (dependency updates; file transfers stop cleanly on cancel and connection loss). Error cases (PR #135): no peer sends a message above the relay's 1 MiB limit any more (that closed its connection) – large video frames travel in parts (protocol 0.5), an oversized clipboard is refused with a note; Dependabot's CRLF `gradlew.bat` normalized. |
| 2026-12-13 | PR #135 merged. Error cases (PR #136): a session recording's screen still of a busy 4K screen could exceed the relay's 1 MiB limit and get the agent disconnected every 500 ms – stills now lower their JPEG quality to fit (or are skipped), and the recorder drops any oversized entry before sealing. |
| 2026-12-14 | PR #136 merged. Error cases (PR #137): file transfers had no flow control – a sender on a faster link than the receiver filled the relay's queue until the relay disconnected the receiver (16 MiB; for the agent that ends the session). Receivers now acknowledge stored chunks (`FileAck`, protocol 0.6), senders keep at most 2 MiB unacknowledged and give up after 60 s without progress – agents (C#, Kotlin) and viewers (browser, desktop). |
| 2026-12-14 | PR #137 merged. Error cases (PR #138): terminal output had no flow control either – `cat` of a large log over a slow supporter link overflowed the relay's queue and got the viewer disconnected. The browser terminal acknowledges processed output (`ShellAck`, protocol 0.7), the agent stops reading the shell at 512 KiB unacknowledged; the elevated-shell router forwards the acknowledgments. |
| 2026-12-14 | PR #138 merged. Error cases (PR #139): a recording that the server could not store (disk full, folder not writable, database error) threw out of the relay loop and disconnected the agent – after every reconnect again. Now the recording ends there (marked truncated, one error log), the session goes on; admin guide EN/DE and ADR-0031 note it. |
| 2026-12-14 | PR #139 merged. Error cases (PR #140): only the server noticed silently dead connections (heartbeat). Agents waited on a dead TCP connection until the operating system gave up – often 15 minutes and more without reconnecting (devices shown offline, sessions frozen) – and viewers showed a frozen picture. Clients now treat 90 s without any frame as lost: C# agents and desktop viewer (`FrameSocket` idle timeout), Android agent, browser viewer (watchdog). |
| 2026-12-14 | PR #140 merged. Error cases (PR #141): after a lost connection the browser viewer only said "reload the page". It now reconnects by itself – a fresh one-time ticket from `GET /sessions/{id}/ticket` (same checks as the page, no-store), waits of 1–15 s, gives up after 3 min or when the session is gone, never after an explained refusal (consent denied, session ended); open terminals are marked ended. Supporter guide EN/DE. |
| 2026-12-14 | PR #141 merged. Error cases (PR #142): after a lost connection the desktop viewer only said "open the session again in the web interface". It now offers **Open again**: the browser (which holds the sign-in) opens `/sessions/{id}/app`, the server checks access and starts the app with a fresh one-time link; the old window closes. Texts EN/DE, supporter guide. |
| 2026-12-15 | PR #142 merged. Phase 13.3 (PR #143): follow-up security review of PRs #121–#142 (`docs/security-review.md`). F10 (low): a consent question stayed open after its viewer left – with the reconnecting browser viewer stale dialogs could stack up and keep the supporter's input paused; agents (C#, Android, through the Windows bridge) now close it and answer nothing. |
| 2026-12-16 | PR #143 merged. Phase 0.4 (PR #144): the owner confirmed Q18 (≤ 50 sessions / ≤ 1000 devices), Q21 (IP ban defaults), Q22 (desktop viewer for Windows and Linux) and Q23 (30 days, Admins only); Q20 keeps only the production domain open. |
| 2026-12-17 | PR #144 merged. Error cases (PR #145): the monitor list was sent only when a viewer joined. A monitor that was unplugged (docking station, projector) left its viewer on a frozen picture, and a viewer that joined while the screen had no monitors (locked) never got any; new or changed monitors stayed unknown. The agent now compares the layout every 3 s, moves viewers of a missing monitor to the primary one and sends the new list; the browser viewer keeps its selection when it still exists. |
| 2026-12-17 | PR #145 merged. Error cases (PR #146): a key or mouse button held while the viewer lost focus (Alt+Tab, a click into another browser tab or window) stayed pressed on the remote computer, because the release never reached the viewer – a stuck Alt turned every later click into Alt+click until the session ended. Both viewers now track what they reported as pressed and release it on focus loss; a lost pointer capture releases only the buttons. A throttled mouse move still queued at a button release went out after it and pressed the button again (found in review); queued moves now go out before every press, release and wheel step. |
| 2026-12-17 | PR #146 merged. Error cases (PR #147): the customer's chat showed whatever author name a viewer wrote into its message, so a supporter could sign as a colleague or as the application itself (security review F11). The agents (C# and Android) now show the name the server reported for that viewer. |
| 2026-12-20 | PR #147 merged. Error cases (PR #156): received file names kept Unicode format characters, so a right-to-left override showed `invoice\u202Efdp.exe` as `invoiceexe.pdf` – in the customer's *Accept file?* question and in the supporter's downloads (security review F12). All receivers now replace control and format characters. |
| 2026-12-20 | PR #156 merged. Error cases (PR #157): an authenticator (TOTP) code could be used several times within its window of about two and a half minutes – ASP.NET Core Identity does not remember used codes (security review F13). Each code now works once per user; the end-to-end tests wait for a fresh 30-second step between sign-ins. The security concept wrongly said ±1 step; Identity allows ±2. |
| 2026-12-21 | PR #157 merged. Error cases (PR #158): the browser viewer asked about every file a customer offered, without the limit of three the agents and the desktop viewer have – a modified ad-hoc agent could flood the supporter's chat with questions – and kept questions open forever, so a late "accept" left a download that never got data (security review F14). It now limits questions and downloads to three together and withdraws questions after two minutes and on a key reset. |
| 2026-12-21 | PR #158 merged. Error cases (PR #159): the browser viewer showed the customer's chat messages at any length and kept every line, as did the chat windows of the Windows and Linux agents – a modified ad-hoc agent could grow the supporter's tab until it fails (security review F15). All chat windows now keep the newest 500 lines; the browser viewer clips author and text like the other receivers. |
| 2026-12-21 | PR #159 merged. Error cases (PR #160): both viewers decoded every JPEG frame as it came – a frame of a few hundred bytes can declare 65535 × 65535 pixels (16 GiB decoded), so a modified ad-hoc agent could exhaust the supporter's memory with one frame (security review F16). The viewers now read the size from the header and drop frames over 16384 px on a side or 64 megapixels. |
| 2026-12-21 | PR #160 merged. Error cases (PR #161): two Admins disabling or demoting each other at the same moment both passed the last-Admin check and left no active Admin (security review F17); a role change could leave a user without any role if adding the new one failed. Both changes now run one at a time, and the new role is added before the old one is removed. |
| 2026-12-21 | PR #161 merged. Error cases (PR #162): a supporter's permissions were fixed when joining a session, so disabling the user, taking the Admin role, reducing their group permission or moving the device affected only later joins – a disabled supporter kept controlling the customer's computer, although the admin guide promised otherwise (security review F18, Medium). Such changes now make the server check every connected supporter again and remove those who lost a permission (`ACCESS_REVOKED`). |
| 2026-12-21 | PR #162 merged. Error cases (PR #163): audit entries, ended sessions and expired IP bans were kept forever – unbounded database growth under attack and no data minimization for IP addresses and names. ADR-0035: hourly retention job, default 90 days (owner's decision), the purge recorded in the hash chain so the integrity check still passes. |
| 2026-12-21 | PR #163 merged. Error cases (PR #164): a permanent device that connected again silently aborted its older connection, which reconnected after a second – two machines with one identity (a VM cloned after enrolling) pushed each other out every second, endlessly. The server now closes the older connection with `SUPERSEDED` and logs a hint; that agent waits five minutes before reconnecting. Admin guide: clone first, then enroll each machine separately. |
| 2026-12-22 | PR #164 merged. Error cases (PR #165): the browser viewer did not acknowledge a frame it could not decode; three such frames in a row filled the agent's window of three, and the picture froze for the rest of the session (no error, no recovery). The viewers now acknowledge every frame, also undecodable or unannounced ones, and the agent counts a full window without acknowledgement for 15 s as lost and continues with a keyframe. |
| 2026-12-22 | PR #165 merged. Error cases (PR #166, ADR-0036, owner's decision): an agent update that starts but cannot connect would have taken devices offline for good – Windows only checked that the service runs, Linux had no rollback at all, and an offline device never receives the fix. The new build now has to connect within three minutes; otherwise the previous version is restored on both platforms and the build is skipped for a day. |
| 2026-12-22 | PR #166 merged. Error cases (PR #167): the admin guide listed settings as planned that were missing or already existed – `Mkits__Security__RequireTwoFactorForUsers` (2FA also for Users) was documented but not implemented; it now is (default off: Users without 2FA are sent to the set-up page and cannot use the Supporter pages, viewer tickets included). `ConsentTimeout` and `SuspendGracePeriod` are marked available, the obsolete `Mkits__Retention__*` rows (replaced by ADR-0035) are removed. |
| 2026-12-22 | PR #167 merged. Error cases (PR #168, owner's decision): the security concept promised re-authentication for sensitive admin actions (T4), which did not exist – whoever sat at an unattended admin screen or held a stolen cookie could change users, permissions and IP lists at once. Such changes now ask for a fresh TOTP or recovery code (valid 10 minutes per circuit; failures count like failed logins). The concept's and protocol's "rekey every 2^32 frames or 24 h" described a mechanism that does not exist (and is not needed within the 8-hour session limit); corrected. |
| 2026-12-22 | PR #168 merged. Error cases (PR #169): the repository's front page still said "early development … Not usable yet" with a "Features (planned)" list (including Android as a platform), and the architecture's data table marked recordings as planned and lacked the recording keys and branding folders – corrected to the state before the first release. |
| 2026-12-22 | PR #169 merged. Error cases (PR #170): on installed agents with a logged-on user, the consent dialog and the session window get their data over the bridge, which dropped the recording flag and the recording state – the customer agreed to a recorded session without being told and saw no banner (security review F19). The bridge now carries both. |
| 2026-12-22 | PR #170 merged. Error cases (PR #171): recordings of the installed Linux agent contained no screen images at all – the engine looked for a `ScreenStreamer` among the handlers, but the service wraps it in a `SwitchableHandler` (X11), and on Wayland only the user's session can capture. Still sources are now found through `IRecordingStillSource` (the switchable handler passes it on while enabled); on Wayland the bridge asks the session window for a still (`StillRequest`/`StillResponse`, 2 s, only plausible JPEGs are accepted from that user-rights process). Windows and ad-hoc agents were not affected. |
| 2026-12-23 | PR #171 merged. Error cases (PR #172): on an installed agent with nobody logged on, the bridge silently dropped what belongs to the user's session – a normal terminal (Windows) never opened and never reported anything, a file sent by the supporter waited two minutes for a decision. Shell and file requests are now forwarded once the session window is up and refused (exit code -1, declined) when there is none; the supporter guide says what needs a logged-on user. |
| 2026-12-23 | PR #172 merged. Error cases (PR #173): when the session window of an installed agent went away during a session (the user logged off, the process crashed), the supporter's terminals in it froze and a file the customer was sending stalled – nobody told the viewers. The bridge now tracks the shells and transfers that live in the session window and reports them as ended (exit code 129, `FileCancel io`). |
| 2026-12-23 | PR #173 merged. Error cases (PR #174): the session window of an installed agent was only started when a session began (or on a consent, shell or file request). A user who logged on while a supporter was already connected – common with the *Notify* policy at the login screen, or after logging off and on again – got no banner showing who was connected, and chat, clipboard and the customer's "send file" stayed dead. The bridge now retries every 10 s while a session runs without a window, and a window that connects late learns the supporters who are already ready. The retry also exposed that a connector answering synchronously (Linux, nobody logged on) left the failed attempt in place for good, so the bridge never tried again even for later consent, shell or file requests. The Linux update-script test (PR #166) now reruns when executing its freshly written stand-in scripts hits ETXTBSY from a concurrent fork in another test (seen once on arm64), and the device agent writes the update health marker before it reports "connected" (the end-to-end test checked it right after the status and failed once on Windows). |
| 2026-12-23 | PR #174 merged. Error cases (PR #175, security review F20): new recovery codes could be generated with nothing but the login cookie – a permanent second factor that also passed the step-up confirmation of PR #168 – and a wrong current password on the account page did not count as a failed login (unlimited guessing with a cookie). Both now need proof (current code / counted like a failed login, lockout, IP ban, audit). |
| 2026-12-23 | PR #175 merged. Error cases (PR #176): the remote shells of the installed Linux agent inherited the service's `UMask=0077` (meant for its own key files), so every file and folder a supporter created as root was root-only – web content behind a 403, configuration other services could not read. Shells now start with the usual root umask 022 (a tiny `sh` sets it and execs the login shell). |
| 2026-12-23 | PR #176 merged. Error cases (PR #177): a failure that still carried the address of a trusted reverse proxy (the proxy did not send `X-Forwarded-For`, or a request came from the proxy network directly) was counted for IP bans like any client – ten failed logins by anyone would ban the proxy and lock out everybody, Admins and agents included. Such failures are no longer counted (logged instead), and an `X-Forwarded-For` from an untrusted sender – the usual sign of a missing `KnownNetworks` entry – is now warned about in the log (once per sender address, decided from the connection address); automatic bans that cover a trusted proxy are not applied to it, while Admin bans and the deny list are. |
| 2026-12-23 | PR #177 merged. Error cases (PR #178): after a user switch (Windows fast user switching, a second graphical login on Linux) the session window of an installed agent stayed in the previous user's – now inactive – session. Whoever sat at the screen, which the supporter was watching, saw no banner of who was connected, and chat and files went to the absent user. The bridge now checks every 10 s that the window runs in the active session and otherwise moves it there (the old window's shells and transfers are reported as ended). |
| 2026-12-23 | PR #178 merged. Error cases (PR #179): whether the Linux service or the session window (Wayland portal) handles screen and input was decided once, at the session start. A session that began at the login screen and continued after the user logged on to Wayland – the usual Ubuntu case – never showed the screen; a switch between X11 and Wayland users broke it too. The bridge now decides again whenever a window connects and while there is none, and the service's screen handlers hand the ready viewers over or take them back (`SwitchableHandler.RefreshAsync`). |
| 2026-12-23 | PR #179 merged. Error cases (PR #180): after a hand-over of the screen (PR #179) – and whenever a Wayland session window came up after the viewer had started – the new side streamed JPEG at default quality, because the viewer sends its codec and frame rate only at its start or on a change. The service's switchable handlers and the bridge now keep each viewer's last quality settings and replay them to the side that takes over. |
| 2026-12-24 | PR #180 merged. Error cases (PR #181): the same hand-over also lost the viewer's monitor selection – the side that took over streamed the primary monitor while the viewer still showed its selection in the list (it keeps a selection that exists in a new monitor list). The replayed view settings (`ViewSettings`, shared by the switchable handler and the bridge) now include the selected monitor, applied before the quality settings. |
| 2026-12-24 | PR #181 merged. Error cases (PR #182, security review F21): a renamed genuine client or a shortcut with `--server` pointed the signed executable at any server, lending the publisher's signature and name to a phishing server (ADR-0019 had called this "no new risk"), and `--server` accepted plain http to remote hosts. Every client now requires https (http only for localhost) from every source, and builds made with `MkitsAllowedServers` accept only the listed hosts – ADR-0019 corrected, releasing guide updated. |
| 2026-12-24 | PR #182 merged. Error cases (PR #183): the admin device list (up to 1000 devices by the owner's sizing) had no search or status filter, sorted by group and name – a device awaiting approval could be buried among hundreds. The page now has a search (name, group, system, agent version, last address), a status filter with a count, and a notice with the number of devices awaiting approval that shows them in one click. |
| 2026-12-24 | PR #183 merged. Error cases (PR #184): an enrollment awaiting approval waited silently until an Admin happened to open the device list – the e-mail notification was still "planned". It is sent now, at most once per 10 minutes with the number of all waiting devices, so a roll-out sends one e-mail. Machine and OS names reported by agents (and the ad-hoc client's machine name) were stored with control and format characters – a line break would reach the e-mail subject, a right-to-left override could disguise a name in the admin UI and audit log; they are cleaned now (`DisplayText`). |
| 2026-12-24 | PR #184 merged. Error cases (PR #185): the audit chain was only verified when an Admin clicked *Verify integrity*, while the retention deleted old entries every hour without checking – a tampered entry was silently erased once it was 90 days old, and the "failed integrity check" e-mail was still planned. The retention now checks the chain once a day before deleting audit entries (also with retention off), e-mails the Admins once per damaged spot and keeps old audit entries for 30 days as evidence before retention goes on (ADR-0035 amended). |
| 2026-12-24 | PR #185 merged. Error cases (PR #186, owner's decision): operators were never told about a new server release – the e-mail was still planned. The server now checks the release feed daily (on by default, ADR-0037). The privacy tables of the admin guide and the security concept still named the old retention (audit log 365 days, failed attempts 30 days) – corrected to 90 days (ADR-0035) and the in-memory failure window. |
| 2026-12-25 | PR #186 merged. Error cases (PR #187): admin e-mails were sent once – a mail server that was down for a moment swallowed the notification for good, which now matters because the integrity failure and a new release are reported only once – and one Admin with a broken address (an exception) stopped the delivery to every Admin after them. Each Admin is now tried on their own, up to three times (after 30 s and 2 min). |
| 2026-12-25 | PR #187 merged. Error cases (PR #188): recordings (up to 2 GiB per session, kept 30 days) could fill the data volume until the database could not write any more – logins, the audit log and new sessions would fail, and the guide only said "keep an eye on the free space". The server now watches the free space (`Mkits:Storage:MinFreeMegabytes`, default 2048): below it recordings stop for good (audited with reason `disk_space`), the Admins get an e-mail at most once a day and `/health` reports `Degraded`. |
| 2026-12-25 | PR #188 merged. Error cases (PR #189): the agent did not follow protocol §5 for incoming files – it asked the customer without a time limit and without noticing that the viewer had withdrawn the offer or left, so a late "accept" created a `.mkits-part` file in Downloads that never received data and held one of the three slots for the rest of the session (after three, every file was refused); open questions did not count toward the limit, so dialogs could pile up; and a Downloads folder that could not be written left the viewer without an answer. The desktop viewer had the same missing timeout. Both now give up after two minutes (late answers are ignored), the agent drops questions of withdrawn offers and departed viewers, open questions count toward the limit, and a failed file creation is answered with "no" at once. |
| 2026-12-25 | PR #189 merged. Error cases (PR #190): sender and receiver both gave up after exactly two minutes, so an "accept" in the last moment arrived after the sender had stopped waiting (network delay) – the receiver then held a partial file that never received data; receivers now stop asking after 110 s (`TransferFiles.QuestionTimeout`, shared by the agent, the desktop viewer and the browser viewer). The browser viewer also withdraws an open question when the customer's side cancels its offer, as the agent and the desktop viewer do since #189. The Android agent (not part of 0.1.0) got the same in #195. |
| 2026-12-25 | PR #190 merged. Error cases (PR #191): nobody could help the last Admin who lost the password, the authenticator and the recovery codes, or whose account was locked or disabled – the only way back was editing the database by hand. New command `recover-admin <user name>` on the server (ADR-0038): new password, two-factor authentication removed, unlocked and enabled, audited `user.recovered`, e-mail to all Admins; no web route. Audit entries are now appended in a write transaction, so the command's second process cannot break the hash chain. |
| 2026-12-25 | PR #191 merged. Error cases (PR #192): agents retried with fixed delays (1 s doubling to 1 min, approval poll 1 min, rejected 5 min). After a server restart or update every agent lost the connection at the same moment and came back in lockstep – in the same second, and again after every doubling – so an office behind one NAT address hit the connection limit (`Mkits:RateLimits:ConnectionsPerMinute`, nginx) together and recovered only slowly. Every agent wait is now a random time in its second half (`RetryDelay.Jitter`), never longer than before. The Android agent (not part of 0.1.0) got the same in #195. |
| 2026-12-25 | PR #192 merged. Error cases (PR #193): the agent updater (Windows and Linux) runs unobserved, and it caught only the exceptions it expected – any other one (an error starting the updater process, a cancelled body read, an unexpected parser error) ended it silently, and the device never updated again until the service restarted. A download whose server or proxy stopped sending after the headers hung forever too (`HttpClient.Timeout` ends with the headers). The updater now logs every failure and tries again at the next check, and a download has a deadline of 10 minutes (`TimeoutException`, nothing left behind). |
| 2026-12-26 | PR #193 merged. Error cases (PR #194): when the consent dialog could not be shown (the window or the user-session process failed, or the bridge broke while sending the question), the agent's question task ended silently with no answer. The supporter waited for the server's consent timeout (2 min) and was then told the customer had not answered. The agent (and the user-session process) now answer "declined" at once and log the failure – fail closed, without the wait. |
| 2026-12-26 | PR #194 merged. Android parity (PR #195, not part of 0.1.0): the notes from #190 and #192 are done – the Android agent asks about incoming files for 110 s (10 s less than the sender waits), closes the question when the supporter withdraws the offer or leaves (no decision, no file; the move to a running transfer happens under one lock), and spreads its reconnect waits over their second half (`RetryDelay.jitter`). |
| 2026-12-26 | PR #195 merged. Error cases (PR #196, docs): nothing said what happens when the server's host name changes – installed agents keep the address they were installed with and never learn a new one, and builds with `MkitsAllowedServers` refuse unknown hosts. The administration guide (§ 5.3, EN/DE) now explains how to move: keep the old name in DNS and the certificate, run `--install --server <new>` without a token on each device (the identity, group and permissions stay), then remove the old name; the installation guide asks for the final name before agents are rolled out (the production domain is still open). |
| 2026-12-26 | PR #196 merged. Error cases (PR #197): the guides recommended a daily backup but only showed a one-off command – no rotation, so daily archives (each as large as the volume, recordings hardly compress) filled the disk they were written to, by default the server's own (`/var/backups`), until the server stopped recordings and finally could not write; a typo in the volume name made `docker run -v` create an empty volume and back that up. New `deploy/docker/mkits-backup.sh`: stops the server only for the copy and always restarts it, keeps the newest `KEEP` (7) archives, refuses without room or without a volume that holds the database; cron example, advice to back up to another disk, restore only into the same or a newer version. Tested against a stand-in for docker (Linux). |
| 2026-12-26 | PR #197 merged. Flaky test (PR #198): `ScreenStreamerTests.H264_CaptureFails_KeyframeIsStillOwed` failed once in CI with three frames instead of one. The test clock (`ManualTime`) only faked the time of day – its timers were real, so the streamer's own 30 fps loop captured frames between the test's steps. Its timers never fire now; the tests drive every tick themselves. |
| 2026-12-26 | PR #198 merged. Error cases (PR #199): the browser viewer showed bare codes for errors it had no text for – a viewer tab left open while the server was updated to a new protocol showed `PROTOCOL_MISMATCH` instead of "reload the page" (also `MESSAGE_TOO_LARGE`, `INTERNAL`, `IP_BLOCKED`). Texts EN/DE for these (desktop viewer: the two it lacked), a sentence for any code of a newer server, and a test that every error a viewer can receive has a text. |
| 2026-12-26 | PR #199 merged. Error cases (PR #204): the installation guide downloaded `docker-compose.yml` and `.env.example` from `main`, which point to the `edge` image – so after the first release a new production installation would still run the development state of `main`, with deployment files that may not match a released image. The release workflow now attaches the deployment files pinned to the release's image (`X.Y`, pre-releases `X.Y.Z-rc.N`; fails if a file still says `edge`), plus `mkits.conf` and `mkits-backup.sh`, and the guide downloads them from `releases/latest/download/`. |
| 2026-12-26 | PR #204 merged. Error cases (PR #205, docs): the planned 1000 devices never fit through nginx as installed by the guide – Ubuntu's `nginx.conf` allows 768 connections per worker (and 1024 open files), every agent or viewer WebSocket takes two (client and upstream side), so on a small server a few hundred devices connected and the rest stayed offline with `worker_connections are not enough` in nginx's error log, although the site allows 2000 agent connections per address. The installation guide (EN/DE) now raises `worker_connections` to 8192 and `worker_rlimit_nofile` to 16384, the site file says why, and the troubleshooting table names the log line. |
| 2026-12-26 | PR #205 merged. Error cases (PR #206): a device's "last seen" was set only when it connected – a device that stayed connected for weeks and was then switched off looked as if it had been gone for weeks, misleading decisions such as removing stale devices or the old host name (#196). The hub now records the time when the device's connection ends (a database error is logged and does not stop the clean-up); the administration guide (EN/DE) says what the column means. |
| 2026-12-26 | PR #206 merged. Error cases (PR #207): running `MKITS-Agent.exe --install` again (an update by hand or through software distribution) stopped the service first; when a later step failed – copying the EXE (a virus scanner holding it, disk full), the service configuration – the installer returned an error and left the service stopped, so the device stayed offline until the next reboot (recovery actions only cover crashes), and a copy that failed half-way could leave a truncated EXE. The new EXE is now copied next to the old one and swapped in, and after a failure the installed agent is started again. |
| 2026-12-26 | PR #207 merged. Error cases (PR #208): `--install --reenroll` deleted the device identity before it saved the configuration with the new token (Windows and Linux) – when saving failed (disk full, permissions), the device was left with neither identity nor token: it could neither connect nor enroll again, and the next restart took it offline for good. The configuration is saved first now (atomically, as before); only then is the identity removed. |
| 2026-12-26 | PR #208 merged. Error cases (PR #209): every background service of the server catches its failures – except the IP ban maintenance (every 5 minutes: purge the failure window, reload bans and lists). A database error there (busy for longer than its timeout, say) escaped `ExecuteAsync`, and .NET's default for that is to stop the whole host: the server shut down, every session ended. It now logs the error and tries again at the next round. |
| 2026-12-26 | PR #209 merged. Error cases (PR #210, docs): that the Windows agent shows only the physical console session and no Remote Desktop sessions was decided in ADR-0001 but appeared nowhere in the guides – an admin trying to support a terminal server or a server used over RDP would see only a login screen, and a supporter signing in on a Windows client during an RDP connection would end that user's connection without warning. The administration and supporter guides (EN/DE) say so now and point to the remote shell for servers. |
| 2026-12-26 | PR #210 merged. Error cases (PR #211): nothing warned before the server's TLS certificate expired – Let's Encrypt stopped its reminder e-mails in June 2025, and a renewal that fails silently (certbot timer, DNS, port 80 blocked) ends every agent connection, viewer and login on the day it expires. The server now reads the certificate of its public address once a day (TLS handshake only, from inside the container; unreachable → one log line) and e-mails the Admins within `Mkits:CertificateCheck:WarnDays` (14) days of expiry, with the certbot commands to check. |
| 2026-12-26 | PR #211 merged. Error cases (PR #212): the 10-minute limit for agent update downloads from #193 counted the whole file. After a server update the whole fleet downloads at once (spread over 30 minutes); on a small uplink each download slows down – with 1000 devices of about 70 MB behind 100 Mbit/s, most of them took longer than 10 minutes, failed, and tried again only 6 hours later. A download is now given up only when nothing arrives for 2 minutes (a stall), with an overall limit of 2 hours for one that trickles. The privacy section also names the certificate check of #211. |
