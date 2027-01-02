# Security review (15.3)

A code-level review of the whole system before the first release, structured along the
[OWASP Application Security Verification Standard (ASVS) 4.0.3](https://owasp.org/www-project-application-security-verification-standard/)
chapters that apply to this product. It complements the threat model in [security-concept.md](security-concept.md).

- **Date:** 2026-11-07 · **Scope:** `main` at the state of PR #62 – server, relay, browser viewer, agent core,
  Windows and Linux agents, deployment files, CI.
- **Method:** reading the code paths that handle input from the network or from less privileged processes, the
  configuration, and the dependency set; automated checks that run on every PR (analyzers, CodeQL, NuGet audit,
  tests). **Not** a penetration test: an external test of the portal, the relay and the end-to-end encryption is
  still recommended before production use (see *Open items*).

## Findings

| # | Severity | Finding | Status |
|---|---|---|---|
| F1 | Medium | GitHub Actions were referenced by mutable major tags (`@v7`). A compromised or re-tagged action would run with the workflow's token – in `publish.yml` with permission to push the server image. | **Fixed:** all actions pinned to commit SHAs (version in a comment); Dependabot (`github-actions`) keeps the pins current. |
| F2 | Medium (availability) | nginx limited every client address to 50 concurrent connections, the agent WebSockets included: more than 50 installed agents behind one NAT address (a normal company network) could not all connect. | **Fixed:** `/ws/agent` allows 2000 connections per address in a zone of its own; browsers (pages and `/ws/viewer`) keep 50 and are not crowded out by agents behind the same address. |
| F3 | Low | Rate limits existed only in the nginx example; other reverse proxies left only the counting of *failed* attempts. | **Fixed (PR #62):** in-app limits per client network (`Mkits:RateLimits`). |
| F4 | Medium | The AppImage build downloaded `appimagetool` and the AppImage runtime from moving `continuous` releases without any check – whatever was published there ended up in the customer client. (Found after the review, when those downloads failed in CI.) | **Fixed (PR #71):** pinned versions, SHA-256 verified, retried downloads. |

No finding of severity *high* or *critical* was found.

### Follow-up review (13.3, 2026-12-06)

Scope: everything added after the first review up to PR #105 – audit CSV export, Linux H.264 through GStreamer and
MIT-SHM capture, session recording (protocol, server storage, agents, player, policies) and the desktop viewer (launch
link, viewer core, app, file transfer, packaging). Same method as above.

| # | Severity | Finding | Status |
|---|---|---|---|
| F5 | Medium (availability) | A recording restarts when an agent sends a new first chunk (sequence 1). The size limit applied per recording, so a hostile ad-hoc agent (anyone with a session code) could restart again and again and fill the server's disk. | **Fixed (PR #106):** the limit counts all recordings of a session together, and a session can start at most 8 recordings. |
| F6 | Low (availability) | Viewer tickets were limited to 10,000 outstanding in total only: one logged-in supporter requesting tickets in a loop could use them all up and lock every other supporter out of the viewer for a minute. | **Fixed (PR #106):** at most 20 outstanding tickets per user; more drop that user's oldest. |
| F7 | Low | Every rejected recording chunk was logged as a warning, so a misbehaving agent could flood the log. | **Fixed (PR #106):** the first rejection per session is a warning, the rest are logged at debug level. |

Checked without findings: the audit export is Admin-only and defuses spreadsheet formulas; recordings are written
`0600`, decrypted only in the server for Admins, every viewing and deletion audited, still positions only decrypt where
a chunk starts; the GStreamer pipeline is built from constants (no values from viewers), MIT-SHM segments are `0600`
and removed right after attaching; the launch link is parsed strictly, the app asks before trusting a new server and
registers its link handler only for the current user (quoted per the desktop-entry spec); viewer-side file transfers
follow the agent's rules (sanitized names, ordered chunks, SHA-256, never overwrite); the viewer downloads are for
supporters only.

### Android agent review (12.x, 2026-12-10)

Scope: the Android agent (`android/`, PRs #107–#120) and, where it shares the design, the C# agents. Method as above,
plus: what a supporter who has been granted control can do with the customer's own questions, and what a compromised
server can do against an agent (the threat model keeps session contents away from the server, §1 of the security
concept).

| # | Severity | Finding | Status |
|---|---|---|---|
| F8 | Medium | Agents answered a `KeyExchange` for every viewer the server announced; the customer's consent was enforced by the relay only. A compromised server could announce a viewer, skip the consent question and get the screen and input of an ad-hoc session – although ad-hoc sessions always ask (ADR-0014). | **Fixed (PR #124):** ad-hoc agents (C# and Android) answer a key exchange only for viewers the customer allowed in their own dialog; the allowance survives a reconnect of the same session and ends when the viewer leaves. Permanent devices keep following the group's policy, which only the server knows. |
| F9 | Low | A supporter with control could answer the customer's questions on the screen: allow a further supporter, accept a file, and on Android start screen sharing again after the customer stopped it. | **Fixed (PR #124):** while the customer has a question open (consent, incoming file, Android's capture dialog), supporters' input is not injected; keys and buttons still pressed are released (C#: `CustomerQuestions`, Android: `SessionController.customerDeciding`). |

Checked without findings: the app's services are not exported (the accessibility service only bindable by the
system), no deep links or other entry points for other apps; https only for the server address, cleartext traffic not
allowed; frames limited to 1 MiB with a bounded receive queue; peer keys must be P-256, sequence numbers protect
against replay, keys are wiped when a viewer leaves; per-viewer state (strokes, streams, file transfers) is removed
when the viewer leaves; input is capped (stroke length and duration, wheel notches, text from single key events);
received files follow the T14 rules and become visible only after the checksum; the clipboard is never read in the
background; the accessibility service reads no screen content apart from the focused text field, reacts to no events
and does nothing outside a session; no logging of codes, tokens or payloads.

### Follow-up review (13.3, 2026-12-15)

Scope: everything merged after the Android review up to PR #142 – branding (#126), release candidates without the
release key (#125), file transfer aborts and flow control (#134, #137), large video frames and the message limit
(#135, #136), terminal flow control (#138), recording storage errors (#139), dead-connection detection (#140), the
browser viewer's reconnect with `GET /sessions/{id}/ticket` (#141) and the desktop viewer's *Open again* (#142).
Method as above, with the question of what a hostile peer (agent, viewer, other website) can do with the new paths.

| ID | Severity | Finding | Status |
|---|---|---|---|
| F10 | Low | When a supporter's connection dropped while the customer was still deciding, the consent dialog stayed open. With the browser viewer now reconnecting by itself (#141), a flaky link could stack several stale dialogs on the customer's screen; while any of them was open, the reconnected supporter's input stayed paused (F9), and an answer to a stale one meant nothing. | **Fixed (PR #143):** the agents (C# and Android) close the question when its viewer leaves or asks again, and answer nothing; the Windows service also closes it in the user's session (bridge message `ConsentCancel`). |
| F11 | Low | The customer's chat showed the author name a viewer wrote into its own `ChatMessage`. A supporter in a session with several supporters could sign as a colleague, or as the application itself (the name system notices use), and ask the customer for something in that name. The payload is end-to-end encrypted, so the relay cannot stamp it. (Found 2026-12-17.) | **Fixed (PR #147):** the agents (C# and Android) show the name the server reported for that viewer in `ViewerJoined.display_name` (from the supporter's account) and ignore the claimed one; the Windows service passes it to the user session with `ViewerReady`. |
| F12 | Low | Received file names kept Unicode format characters. With a right-to-left override, `invoice\u202Efdp.exe` is shown – in the customer's *Accept file?* question and in the supporter's download list and folder – as `invoiceexe.pdf`. Any ad-hoc customer (anyone with a session code) could send a supporter a program that looks like a document. (Found 2026-12-20.) | **Fixed (PR #156):** all receivers (C# agents and desktop viewer via `TransferFiles`, Android, browser viewer) replace control and format characters with `_`. |
| F13 | Low | ASP.NET Core Identity accepts an authenticator code for about two and a half minutes (the current 30-second step ± 2) and as often as it is entered. A code seen over the shoulder, in a screen recording or captured by a phishing page together with the password could sign in again within that time. RFC 6238 §5.2 asks verifiers to reject a second use. (Found 2026-12-20.) | **Fixed (PR #157):** `SingleUseAuthenticatorTokenProvider` replaces Identity's authenticator provider and accepts each code once per user (remembered in memory for 5 minutes; failed attempts still count for lockout and the IP ban). |
| F14 | Low | The browser viewer asked the supporter about every file the customer offered, without the limit the agents and the desktop viewer have. A (modified) ad-hoc agent could fill the supporter's chat with thousands of *Accept?* questions. It also had no decision timeout: a question answered after the customer's side gave up (two minutes) left a download that never received data. (Found 2026-12-21.) | **Fixed (PR #158):** at most three questions and downloads together, as in the desktop viewer; further offers are declined without asking. Unanswered questions are withdrawn after two minutes and when the keys are reset. |
| F15 | Low | The browser viewer showed chat messages from the customer at any length and kept every line, and the chat windows of the Windows and Linux agents kept every line too. A (modified) ad-hoc agent sending 1 MiB messages as fast as the relay allows could grow the supporter's browser tab until it fails; a long session grows the agents' windows without bound. The desktop viewer and the Android agent already kept 500 lines. (Found 2026-12-21.) | **Fixed (PR #159):** the browser viewer clips author (100) and text (4000) like the other receivers; all chat windows keep the newest 500 lines. |
| F16 | Low | Both viewers decoded every JPEG frame the agent sent. A JPEG of a few hundred bytes can declare 65535 × 65535 pixels – 16 GiB once decoded – so a (modified) ad-hoc agent could make the supporter's browser tab or desktop viewer run out of memory with one frame. (Found 2026-12-21.) | **Fixed (PR #160):** the viewers read the size from the JPEG header first (`jpeg.ts`, `JpegHeader`) and drop frames over 16384 px on a side or 64 megapixels; a broken header is dropped too. The frame is still acknowledged, so the stream continues. |
| F17 | Low | The rule "the last active Admin cannot be disabled or demoted" was checked and then applied without serialization. Two Admins disabling or demoting each other at the same moment both passed the check and left no active Admin – recoverable only by editing the database, as the setup page exists only before the first Admin. A role change also removed the old role before adding the new one, so a failure in between left a user without any role. (Found 2026-12-21.) | **Fixed (PR #161):** disabling and role changes run one at a time (single server instance); a role change adds the new role first. |
| F18 | Medium | A supporter's permissions were fixed when the viewer joined a session. Disabling the user, taking the Admin role, reducing their group permission or moving the device to another group affected only later joins: a supporter who was just disabled – e.g. when leaving the company – kept watching and controlling the customer's computer until they left the session. The admin guide promised that disabling ends the user's sessions. (Found 2026-12-21.) | **Fixed (PR #162):** these changes signal `AccessChanges`; the session hub checks every connected supporter again (`SessionService.GetViewerPermissionsAsync`, role from the database) and removes those who lost any permission they joined with – error `ACCESS_REVOKED` to the viewer, `ViewerLeft` to the agent, audited; the session goes on. |
| F19 | Medium | On installed agents (Windows service, Linux system service) the consent dialog and the session window run in the logged-on user's session and get their data over the local bridge. The bridge carried neither the recording flag of the consent question nor the recording state: whenever someone was logged on, the customer agreed without being told that the session would be recorded and saw no recording banner – ADR-0018/0031 promise both, and the customer's right to refuse a recording depends on it. (Found 2026-12-22.) | **Fixed (PR #170):** `ConsentRequest` carries the recording flag, and the new bridge message `Recording` shows and hides the banner (also sent to a user-session window that comes up late). |
| F20 | Medium | Two gaps on the user's own account page. (1) "Generate new recovery codes" needed nothing but the login cookie: whoever sat at an open browser or held a stolen cookie could mint ten recovery codes – a permanent second factor, which also passed the confirmation of sensitive admin changes (PR #168). (2) A wrong current password when changing the password did not count as a failed login, so the form allowed unlimited guessing of the password with only a cookie. (Found 2026-12-23.) | **Fixed (PR #175):** new recovery codes need a current authenticator code (or an old recovery code); a wrong code and a wrong current password count towards the account lockout and the IP ban and are audited; a locked-out account cannot use either form. |
| F21 | Medium | The ad-hoc client takes its server from the file name (ADR-0019), and both clients accept `--server`. A renamed genuine client, or a shortcut with `--server`, pointed the signed executable at any server – lending the publisher's signature and name to a phishing server (ADR-0019 had called this "no new risk"). `--server` also accepted plain http to remote hosts. (Found 2026-12-24.) | **Fixed (PR #182):** every client accepts only https (http just for `localhost`) from every source; builds made with `MkitsAllowedServers` accept only the listed hosts (file name, `--server`, connect dialog, `--install`); ADR-0019 corrected, releasing guide: signed builds should be made that way. |
| F22 | Low | The documentation promised hashed recovery codes and protected authenticator keys, but ASP.NET Core Identity stores both in clear text: a copy of the database alone (support case, stray backup) held working second factors of every user; only the passwords are hashed. Also, the login answered unknown and disabled user names without computing a password hash, so the response time told which names exist. (Found 2026-12-30.) | **Fixed (PR #265):** both are encrypted with Data Protection, bound to the user; values of older versions are encrypted at the next start. The keys are in the same data volume, so a copy of the *whole* volume still has to be protected. The login computes a hash in every case. |
| F23 | Medium | The pages *Sessions* and *My devices* were authorized once, when opened, and then refreshed themselves with the role of that moment: the open page of a disabled user, or of a former Admin, went on listing sessions and devices (names, customers, online state) for as long as it stayed open, and a former Admin could end other supporters' sessions from it. Connecting was not possible: the viewer's ticket checks the login again. (Found 2026-12-30.) | **Fixed (PR #266):** both pages read the access from the database before every refresh and action (`UserAccessReader`: account active, security stamp, role, two-factor) and otherwise show only a notice. Every login has an id; logging out revokes it (`RevokedLogins`, stored with the user), so open tabs and copied cookies of that login end too, other logins of the user stay. |
| F24 | Medium | Ending a session marked it as ended in memory first and then stored it. If storing failed (database busy, disk full) or was canceled – the customer's client ends the session and closes its connection at once –, the connections stayed open and later attempts were ignored: the supporter remained connected, and with a failed write the relay went on forwarding. A withdrawn permission or a disabled device was not enforced either if the database failed at that moment. The customer's client itself ends its capture when it ends the session, which limited the effect. (Found 2026-12-30.) | **Fixed (PR #267):** ending closes the connections in every case and is not canceled with the caller's connection; unstored ends and failed access checks are repeated with the next tick (5 s). Tests in `RelayTests`. |
| F25 | Low | Ad-hoc client on Windows: if the session ended while the customer's Windows prompt (UAC) for administrator mode was open, the helper with SYSTEM rights that started afterwards stayed until the customer closed the window. Nobody was connected any more, so it was not reachable for a supporter, but it had no reason to run. | Fixed: a helper that arrives after the end is shut down at once |
| F26 | Medium | Installed agent: *End session* was sent once. On a connection that was already dead (up to 90 s before anybody notices), it got lost; after the reconnect the server resumed the session, and with the policies *Notify only* and *Silent* the supporter was back although the user had ended it. | Fixed: the agent remembers the end until the server confirms it, drops the connection after 5 s without a confirmation, and refuses the session if it is resumed (`DeviceAgent.EndSessionAsync`, `RefuseEndedSessionAsync`) |
| F27 | Medium | Installed agent: a supporter who may only open a terminal or receive files could take the device offline by closing the terminal or canceling the file while data was being sent on a slow line: canceling a running WebSocket send aborts the connection, and the Windows service did not notice that its work had ended. The user could do the same by suspending the session window's process. | Fixed: a started send is always completed (`SendGate`), an aborted connection is a lost one (`FrameSocket`), a hanging window is replaced, and the service restarts after any unexpected end |
| F28 | Low | Linux on Wayland: when the user stopped the sharing in the desktop's own indicator, nobody noticed: the viewers kept the last picture, and a supporter who connected later still got it. No new pictures were sent and no input was accepted. | Fixed: the portal's `Closed` signal and the loss of the portal or PipeWire end the screen for all viewers; the user's decision is final for the session (`PortalSession.ClosedByDesktop`, `LazyWaylandDesktop.Start`) |
| F29 | Medium | Ad-hoc client on Windows: administrator mode always started its SYSTEM helper in the physical console session. When the customer worked over Remote Desktop (a terminal server, or a second user after a user switch), the supporter then saw and controlled the login screen or the desktop of whoever was logged on at the console, who had not agreed to anything. It needed the customer's administrator rights (UAC). (Found 2026-12-31.) | Fixed: the helper starts in the session the client runs in (`ElevatedSessionConfig.ClientSession`); Ctrl+Alt+Del, which Windows raises at the console, is only passed on when that is the console |
| F30 | Medium | The agents send every text the customer copies during a session to the supporter. Two texts were never meant to go there: (1) If another program held the clipboard when a supporter connected or sent a text, the next check took the customer's old content for a change and sent it. (2) A password copied from a password manager was sent like any other text, although such programs mark it. (Found 2026-12-31.) | Fixed: `ClipboardHandler` takes the first content it can read after such a moment only as the starting point; text marked with Windows' clipboard formats for this purpose or KDE's `x-kde-passwordManagerHint` counts as no text (`WindowsClipboard`, `SecretClipboard`) |
| F31 | Low | The desktop viewer stored files from customers without Windows' mark for files from the internet (*Mark of the Web*). A program or an Office document from an ad-hoc customer, whom the supporter may not know, opened without the usual warnings; the browser viewer's downloads had the mark. (Found 2026-12-31.) | Fixed: `TransferFiles.MarkAsFromInternet` before the file gets its name |
| F32 | High | Installed agent on Linux: the master side of every terminal was opened without close-on-exec, so programs the service started afterwards inherited it. One of them is the session window, which runs as the logged-on user. If a user logged on (or the window was started again) while a supporter had an *Admin terminal* open, a program of that user could take the descriptor from the window's process and type into the root shell: local user to root. (Found 2026-12-31, never released.) | Fixed: `O_CLOEXEC` when the terminal is opened (`PtyShellHost`); a test starts another program and checks its descriptors |
| F33 | Low | Ad-hoc client on Windows: PowerShell and cmd were started by name. Windows looks in the folder of the running program first, normally Downloads: a `powershell.exe` or `cmd.exe` that a website had put there would have run with the customer's rights when the supporter opened a terminal. The SYSTEM helper and the service run from protected folders and were not affected. (Found 2026-12-31.) | Fixed: full paths into the system folder (`ConPtyShellHost.CommandLines`) |
| F34 | Medium | The server kept a device's consent policy from the moment the device connected. If an Admin changed the group from *Silent* or *Notify only* to *Always ask*, devices that were online – often for weeks – were still opened without a question until they connected again. Also, a device that was disabled or removed at the very moment it connected stayed connected and was shown online; no session could be opened on it. (Found 2026-12-31, never released.) | Fixed: the policy and the status are read when the session starts (`SessionHub.StartDeviceSessionAsync`); a change during the connection attempt is noticed and checked again (`DeviceService.Changes`), and the relay is told right after the change is stored, not after its audit entry, which may fail |
| F35 | Low | The retention trusted the server's clock. A server that started with a date in the future (empty clock battery, restored virtual machine, a manipulated time source) deleted all recordings, ended sessions and the whole audit log within seconds, for good. Time limits in memory (viewer tickets, the second-factor confirmation of sensitive actions) followed the clock too: set back by hours, they lasted that much longer. (Found 2027-01-02, never released.) | Fixed: after a jump ahead nothing is deleted for a day, the jump is recorded and the Admins get an e-mail (ADR-0035); time limits in memory use a clock that only goes forward (`SteadyClock`). The memory of used authenticator codes stays on the server's clock on purpose, like the codes themselves. |
| F36 | Medium | `mkits-backup.sh` set a strict umask, but the archive is written by a process in a container, which does not know it: unless the backup folder itself was closed, every user of the server could read the archive with all keys, recordings and second factors. (Found 2027-01-02, never released.) | Fixed: both scripts create the archive themselves, for root only and not through an existing file or link, before the container writes into it (tests and CI check the mode). |

Checked without findings:

- **Ticket endpoint:** same policy and per-session checks as the viewer page, `no-store`, ticket limit per user (F6). The
  sign-in cookie is `SameSite=Strict`, so another website cannot even make the browser send it; without CORS a page
  could not read the ticket anyway.
- ***Open again*:** opens only `https://<server of the accepted link>/sessions/<GUID>/app`; all checks happen in the
  browser's signed-in session. The desktop app still holds no credentials.
- **Resume tokens of viewers** (protocol 0.9): 256 random bits, kept in the viewer's memory only, hashed on the server, valid
  for at most 5 minutes after the loss. The server checks the account, the permissions and the display name again. The
  customer's agent carries the consent over only for an id it allowed, the same name and no additional permission. A
  compromised server gains nothing: it could always have continued under the allowed id itself.
- **Flow control** (`FileAck`, `ShellAck`): acknowledgments are matched per viewer and transfer/shell and only move
  forward; a viewer that lies can only stall or flood its own transfer, and the relay's limits still apply.
- **Video parts:** receivers accept at most 32 parts of 768 KiB per frame (24 MiB) and drop anything out of order or
  oversized; senders never exceed the relay's 1 MiB message limit (a peer that does is disconnected).
- **Branding:** the logo is read once at startup from `<data>/branding/` (plain file name, PNG/JPEG/WebP checked by
  content, ≤ 512 KB, served with `nosniff`); the accent color is validated as `#RRGGBB` before it reaches CSS; texts are
  HTML-encoded.
- **Release candidates:** agents built without the release key have no trusted key and never apply updates
  (`AgentUpdateClient.Enabled`).
- **Recording storage errors:** the session goes on (as at the size limit) and one error is logged per session – an
  agent cannot use it to flood the log.

## Verified areas

| ASVS chapter | What was checked | Result |
|---|---|---|
| V1 Architecture | Trust boundaries (browser, relay, agents, SYSTEM/root helpers), E2E encryption keeps the relay out of session contents (ADR-0005), ADRs for every security-relevant decision | ✓ |
| V2 Authentication | ASP.NET Core Identity password hashing, TOTP 2FA (mandatory for Admins), recovery codes, first-run setup only with a one-time token from the log (constant-time comparison, serialized, consumed on success), failures counted towards IP bans | ✓ |
| V3 Session management | Cookies `HttpOnly`, `SameSite=Strict`, `Secure` behind TLS, 8 h sliding lifetime, security stamp revalidation (sign-out within a minute after password/2FA reset or disabling) | ✓ |
| V4 Access control | Role policies on every page/endpoint; device-group permissions checked on the server per action and per channel on the relay; `shell_admin` checked by the agent (ADR-0029); one-time viewer tickets bound to user and session (no cookie on the WebSocket → no cross-site WebSocket hijacking) | ✓ |
| V5 Validation, encoding | Protobuf frames size-limited (1 MiB, control frames smaller) and parsed defensively; HTML output encoded (Blazor, `HtmlEncoder` in the viewer page, JSON text block escaped); the viewer renders remote text only as text nodes; no raw SQL apart from a constant `PRAGMA`; file names from the network sanitized (no paths, device names, control characters), files never overwritten | ✓ |
| V6 Cryptography | ECDH P-256 + HKDF + AES-256-GCM per viewer and direction, sequence numbers against replay, security code for out-of-band comparison, device-signed ephemeral keys verified by the viewer, ECDSA device identities, hashed session codes and enrollment tokens, `RandomNumberGenerator` everywhere | ✓ |
| V7 Errors, logging | No secrets in logs (agent core: never tokens, codes, keys, payloads – tested for the enrollment token; the setup token is the documented exception), tamper-evident audit log with hash chain, generic error pages | ✓ |
| V8 Data protection | Agent identities DPAPI-protected (Windows) / root-only files (Linux), data folders ACL-restricted, the enrollment token deleted after enrollment, no caching of the viewer page (`no-store`) | ✓ |
| V9 Communication | TLS 1.2/1.3 and HSTS in the nginx example, agents only `wss://` except an explicit development `--server http://…`, forwarded headers only from configured proxies | ✓ |
| V10 Malicious code, supply chain | Agent updates only with a release-key-signed manifest and hash check, rollback (ADR-0023); dependencies pinned centrally, licenses checked (`THIRD-PARTY-NOTICES.md`), NuGet audit fails the build on known vulnerabilities, `npm audit`: 0 findings; Actions pinned (F1) | ✓ |
| V12 Files | Uploads/downloads only through the E2E file channel with size limits and SHA-256; installer downloads only for Admins; update files public but signed, channels from a fixed list (no paths from the request); the session code reaches the client download only by `POST` (not in logs or history) | ✓ |
| V13 API / WebSocket | Relay authenticates before anything else (code, resume token, device signature, viewer ticket), flow control with drop/disconnect thresholds, viewer limit per session, rate limits on connection attempts | ✓ |
| V14 Configuration | Options validated at startup, security headers incl. strict CSP on every response, server image runs as non-root user, no secrets in the repository (release key created by the owner, docs/development.md) | ✓ |

Local privilege boundaries on the agents were reviewed as well: the SYSTEM helper pipes accept only SYSTEM and the
session's user, verify the client process id and deny network logons; helper requests are validated (monitor ids,
clamped values, string lengths, at most 8 streams, codec checks); the user-session bridge on Linux runs over the
stdio of a process started by the service, not over a socket other users could reach.

## Open items

- **External penetration test** of portal, relay and E2E crypto (recommended before production use; 15.3 stays
  partially open until then).
- **Signed releases:** the release key for agent updates and, if wanted, an Authenticode certificate for the Windows
  EXE are created by the owner (10.4, 16.3); until then Windows SmartScreen warns (ADR-0009).
- **Repository settings** (1.7): branch protection, private vulnerability reporting, secret scanning – owner.
- **IPv6 rate limits** count per `/64` like IP bans; providers handing out larger prefixes per customer can be covered
  with `Mkits:IpBan:IPv6PrefixLength`.
