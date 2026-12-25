# Architecture Decision Records

Each significant decision is recorded as one file `NNNN-short-title.md` (copy [template.md](template.md)).
ADRs are never edited after acceptance except for status changes; a new ADR supersedes an old one.

Statuses: Proposed · Accepted · Superseded by ADR-XXXX · Deprecated

| ADR | Title | Status |
|---|---|---|
| [ADR-0000](0000-license-and-languages.md) | License AGPL-3.0, English internally, UI in English and German | Accepted |
| [ADR-0001](0001-session-types.md) | Graphical console sessions and remote shell | Accepted |
| [ADR-0002](0002-technology-stack.md) | .NET 10 / C# as main stack, Kotlin for Android | Accepted |
| [ADR-0003](0003-viewer.md) | Browser viewer first, native desktop viewer later | Accepted |
| [ADR-0004](0004-ad-hoc-flow.md) | Supporter creates the ad-hoc session code | Accepted |
| [ADR-0005](0005-transport.md) | Relay-only transport via WebSocket Secure on port 443 | Accepted |
| [ADR-0006](0006-database.md) | SQLite as database | Accepted |
| [ADR-0007](0007-mvp-scope.md) | MVP feature scope | Accepted |
| [ADR-0008](0008-authentication.md) | Local accounts with TOTP two-factor authentication | Accepted |
| [ADR-0009](0009-code-signing.md) | Code signing deferred | Accepted |
| [ADR-0010](0010-server-deployment.md) | Server delivered as Docker / Compose | Accepted |
| [ADR-0011](0011-linux-display-servers.md) | Linux agent supports X11 and Wayland from the start | Accepted |
| [ADR-0012](0012-android.md) | Android: accept OS limitations, native Kotlin app, APK from own server | Accepted |
| [ADR-0013](0013-device-groups.md) | Permanent devices organized in groups with per-group permissions | Accepted |
| [ADR-0014](0014-consent.md) | Consent policy | Accepted |
| [ADR-0015](0015-security-features.md) | Planned security features | Accepted |
| [ADR-0016](0016-repository.md) | Public GitHub repository with GitHub Actions | Accepted |
| [ADR-0017](0017-protocol-serialization.md) | Protocol Buffers for the wire protocol | Accepted |
| [ADR-0018](0018-e2e-and-recording.md) | End-to-end encryption and session recording | Accepted |
| [ADR-0019](0019-ad-hoc-client-configuration.md) | Ad-hoc client receives server address and code via file name | Accepted |
| [ADR-0020](0020-web-ui-blazor.md) | Blazor Web App for the server UI | Accepted |
| [ADR-0021](0021-windows-elevated-ad-hoc.md) | Elevated ad-hoc mode on Windows (temporary service + SYSTEM helper) | Accepted |
| [ADR-0022](0022-windows-permanent-agent.md) | Permanent Windows agent (service + on-demand helper) | Accepted |
| [ADR-0023](0023-agent-auto-update.md) | Signed agent auto-update | Accepted |
| [ADR-0024](0024-windows-deployment-without-msi.md) | Windows deployment without an MSI package | Accepted |
| [ADR-0025](0025-linux-permanent-agent.md) | Permanent Linux agent (systemd service + session window) | Accepted |
| [ADR-0026](0026-wayland-portal.md) | Wayland through xdg-desktop-portal and PipeWire | Accepted |
| [ADR-0027](0027-video-codecs.md) | Video codecs – negotiation, per-viewer H.264 streams, JPEG fallback | Accepted |
| [ADR-0028](0028-elevated-shell.md) | Elevated remote shell | Accepted (permissions: superseded by ADR-0029) |
| [ADR-0029](0029-admin-shell-permission.md) | A separate permission for administrator shells | Accepted |
| [ADR-0030](0030-linux-h264-gstreamer.md) | Linux H.264 through the system's GStreamer | Accepted |
| [ADR-0031](0031-recording-format.md) | Session recording – contents, keys, transport and playback | Accepted |
| [ADR-0032](0032-native-viewer-launch.md) | Native viewer – started from the browser with a one-time link | Accepted |
| [ADR-0033](0033-android-agent-structure.md) | Android agent – project structure, libraries and first scope | Accepted |
| [ADR-0034](0034-branding.md) | Branding – name, logo, accent color and portal text from the configuration | Accepted |
| [ADR-0035](0035-history-retention.md) | History retention – audit log, ended sessions, IP bans (default 90 days) | Accepted |
| [ADR-0036](0036-update-health-check.md) | Update health check – the new build must connect, or the previous one returns (Windows and Linux) | Accepted |
| [ADR-0037](0037-server-update-check.md) | Server update check – ask the release feed daily, on by default | Accepted |
| [ADR-0038](0038-admin-recovery-command.md) | Admin recovery – a command on the server, not a web page | Accepted |
