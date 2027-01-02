# Security concept

> Status: **specification (Phase 2)**. This document is the reference for security reviews (Phase 15).
> MKITS-SupportSuite grants remote control over computers – every design decision assumes hostile network input.

## 1. Assets

| Asset | Why it matters |
|---|---|
| Control over end devices | full compromise of customer machines |
| Session content (screen, keystrokes, files, shell) | confidential customer data |
| User accounts (especially Admins) | can enroll devices, read audit logs, change policies |
| Device keys, enrollment tokens | impersonation of devices, rogue device enrollment |
| Server keys (Data Protection, update signing, recording key) | forging cookies, distributing malicious updates, reading recordings |
| Audit log | accountability; must not be silently altered |

## 2. Actors and trust boundaries

```
 Internet (untrusted) │ Reverse proxy (trusted for X-Forwarded-*) │ Server process (trusted) │ /data volume (trusted, protect!)
 ────────────────────────────────────────────────────────────────────────────────────────────────────────────────────────
  Guests, customers,    nginx: TLS, request limits                   authN/authZ, broker,       SQLite, keys, recordings
  supporters, agents,                                                relay
  attackers
```

- The server trusts `X-Forwarded-For/Proto` **only** from configured proxy addresses (`Mkits:ReverseProxy:KnownProxies/KnownNetworks`). Otherwise the client IP would be spoofable and the IP ban service useless.
- End users trust the agent they run; the agent trusts the server's TLS certificate (system trust store, optional pinning for permanent agents).
- Session content is protected end-to-end (ADR-0018): a compromised server can deny service and see metadata, but reading content requires an active MITM, which the SAS fingerprint and device-key signatures reveal.

## 3. Threats and mitigations

| # | Threat | Mitigation |
|---|---|---|
| T1 | Password guessing / credential stuffing | IP ban service (5 failures in 10 min → 7-day ban, allow/deny lists), ASP.NET Core Identity lockout, PBKDF2 password hashing (Identity v3 hasher), password policy, mandatory TOTP for Admins (optional-enforceable for Users) |
| T2 | Session code guessing | 8-digit codes, 10-min validity, single use, hashed storage, failures counted by the IP ban service, rate limiting on code endpoints (nginx and in-app per client network, `Mkits:RateLimits`; WebSocket connection attempts too) |
| T3 | Client IP spoofing via headers | forwarded headers accepted only from known proxies; forward limit 1 by default |
| T4 | Session hijacking (cookies) | `__Host-` cookies, `Secure`, `HttpOnly`, `SameSite=Strict`, short sliding expiration, re-authentication for sensitive admin actions (a fresh TOTP or recovery code before changes of users, devices, groups, permissions, tokens and IP lists; valid 10 min per circuit, `StepUpPrompt`), cookie invalidation on password/2FA change; viewer connections end with the login they were opened with (`LoginReference`) |
| T5 | CSRF / clickjacking / XSS | antiforgery tokens on all state-changing forms, `Content-Security-Policy` without `unsafe-inline` scripts, `X-Frame-Options: DENY` / `frame-ancestors 'none'`, output encoding by Razor; the viewer page additionally allows inline *styles* (xterm.js), never inline scripts |
| T6 | Unauthorized device access | per-group permissions checked server-side for every action (view, control, files, shell; `shell_admin` additionally by the agent, ADR-0029); viewer tickets are single-use, 60-s, bound to user + session |
| T7 | Rogue agent enrollment | enrollment tokens: random 256 bit, hashed, expiry + max uses, revocable; enrolled devices must be approved by an Admin if the group requires it |
| T8 | Device impersonation | device authenticates by ECDSA P-256 signature over a server nonce; private key stored with OS protection (Windows: DPAPI machine scope / CNG; Linux: root-only file 0600) |
| T9 | Server reads session content | E2E encryption (ECDH P-256 + HKDF + AES-256-GCM), SAS fingerprint, device-key signature on ephemeral keys; exception: recorded sessions, announced to all participants (ADR-0018) |
| T10 | Replay / reordering on the session plane | GCM nonce from per-direction sequence numbers, strictly increasing; a new key exchange on every (re)connect, and an exhausted sequence space refuses to encrypt |
| T11 | Malicious update to agents | updates signed with an offline-generated ECDSA P-256 update key; public key compiled into the agent; agent verifies before installing; downgrade protection by version check |
| T12 | Abuse by scammers ("tech support scam") | consent dialog naming operator and supporter, permanent on-screen banner, *End session* always available, no hidden mode for ad-hoc, server address shown in client; ad-hoc agents exchange keys only with supporters allowed in their own dialog (not on the server's word alone), and no supporter input is injected while the customer has a question open |
| T13 | Privilege escalation through the agent | Windows: helper pipe ACL SYSTEM + the customer's SID only, single connection, client PID and server image verified (ADR-0021); UI process unprivileged; no remote command reaches the service without an authenticated, consented session; shell `elevated` requires the session to run elevated (ad-hoc: administrator mode after the customer's UAC consent) and the permission `shell_admin`, checked by the agent; a refused request is never downgraded (ADR-0028/0029) |
| T14 | Path traversal / malicious files in transfers | receiver sanitizes names (no paths, reserved names, control and format characters such as bidirectional overrides, length), writes to the user's download folder, never executes; size limits; SHA-256 verification |
| T15 | Denial of service | nginx connection/request limits, server message size limits, per-IP connection caps, video backpressure, bounded queues |
| T16 | Audit log tampering | append-only table, each entry contains `SHA-256(previous_hash ‖ entry)`; integrity check in the admin UI and daily by the server (e-mail to the Admins; old entries kept for 30 days as evidence); export for external archiving; retention deletes old entries only together with an `audit.purged` entry that anchors the remaining chain (ADR-0035) |
| T17 | Secrets in logs | structured logging with explicit fields; codes, tickets, tokens, passwords and keys are never logged; IPs are logged (needed for bans) with configurable retention |
| T18 | Supply chain | central package versions, Dependabot, CodeQL, `NU190x` vulnerability audit fails the build, reproducible Docker build, license check |

## 4. Authentication details

- **Accounts:** ASP.NET Core Identity on SQLite. Roles: `User`, `Admin` (`Guest` = unauthenticated, not stored).
- **First run:** if no Admin exists, the server prints a one-time **setup token** to the log; `/setup` requires it to create the first Admin (prevents takeover of fresh installs).
- **Admin recovery (ADR-0038):** an Admin who lost the password or the second factor is recovered with the command `recover-admin <user name>` on the server. There is no web route; the command needs a shell on the server, which is the same trust as the setup token. It sets a new password, removes the second factor and ends the account's other logins. It is audited as `user.recovered`, and all Admins get an e-mail.
- **TOTP (RFC 6238):** 30-s steps, ±2 steps tolerance (ASP.NET Core Identity), every code accepted only once per user (`SingleUseAuthenticatorTokenProvider`, RFC 6238 §5.2), 10 single-use recovery codes. Authenticator keys and recovery codes are encrypted in the database with Data Protection (`MkitsUserStore`): a copy of the database without `/data/keys` contains no usable second factor. Mandatory for Admins; `Mkits:Security:RequireTwoFactorForUsers` makes it mandatory for Users (Supporter policy, checked against the database).
- **Failed attempts** of all kinds (password, TOTP, session code, enrollment token, viewer ticket, device signature) feed the IP ban service with a `kind` tag. For enrollment only *unknown* tokens count: a genuine token that has expired, been revoked or used up cannot be guessed (256 bit), so refusing it without counting gives an attacker nothing, while counting it would let a deployment that outlived its token ban a whole office (it is logged as a warning instead). Viewer tickets (256 bit) likewise: a used or expired ticket is refused without counting – a launch link opened twice or answered late must not ban a support team.

## 5. IP ban service

- Sliding window per IP: default **5 failures within 10 minutes → ban for 7 days** (all configurable).
- **Allow list** (CIDR): never banned (e.g. office network). **Deny list** (CIDR): always rejected.
- Bans are enforced as the first middleware (before authentication) and on WebSocket upgrade; banned IPs receive `403` without ban details (no reason, no duration). A browser request gets a short page that says the address is blocked and shows that address (its own), so a customer can give it to the administrator; agents, WebSockets and API calls get an empty body.
- Bans persist in SQLite; counters in memory. Admins can view, create and lift bans; every ban/unban is audited; optional e-mail notification to Admins (SMTP).
- IPv6: counted and banned per **/64** by default (configurable), as single addresses are cheap to rotate.

## 6. Key management

| Key | Where | Rotation |
|---|---|---|
| Data Protection keys (cookies, antiforgery, second factors) | `/data/keys`, not encrypted themselves – restrict access to the data volume and protect its backups | automatic (90 days) |
| Device key pair | on the device | on re-enrollment |
| Ephemeral session keys | memory only | per session / rekey |
| Update signing key | **offline**, never on the server | manual, key id in signature |
| Recording key | `/data/keys/recording` | configurable; old keys kept for playback |

## 7. Platform security

- **Windows:** respects UAC – remote elevation always requires a UAC prompt answered on the device (ad-hoc) or a service installed by an Admin (permanent). The secure desktop is only accessible from the SYSTEM helper. Binaries will be Authenticode-signed before production (ADR-0009).
- **Linux:** root service + per-session user helper; Wayland access only through xdg-desktop-portal (user consent); no `setuid` binaries.
- **Android:** MediaProjection consent per session, Accessibility Service enabled by the user (ADR-0012); the app shows a persistent notification during sessions.

## 8. Privacy

- Data minimization: only metadata needed for operation and audit is stored.
- Retention defaults: audit log, ended sessions and expired IP bans 90 days (ADR-0035), recordings 30 days – configurable; failed attempts are counted in memory only (10-minute window).
- Outbound: besides e-mail, the server only asks the GitHub release feed once a day for a newer version (version only, no user data; `Mkits:Updates:CheckForServerUpdates`, on by default – decided by the owner).
- Recording is visible to all participants before and during the session.
- The operator is the data controller; the admin guide lists what is stored (see [guides](guides/en/administration.md)).
