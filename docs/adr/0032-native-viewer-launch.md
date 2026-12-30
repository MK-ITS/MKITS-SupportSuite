# ADR-0032: Native viewer – started from the browser with a one-time link

- **Status:** Accepted
- **Date:** 2026-12-05

## Context

ADR-0003 plans a native desktop viewer (C#, Avalonia) next to the browser viewer, with the same protocol. Open were
how a supporter gets from the web UI into the app, how the app authenticates, which platforms it supports and how it
is shipped. Constraints: the app must not become a second login path (passwords, 2FA, passkeys, IP rules and the
audit trail all live in the web UI); a link can come from anywhere; the browser viewer must keep working unchanged.

## Options considered

1. **Login in the app** – the app talks to the server's login (password + TOTP/passkey) and keeps its own session.
   A second authentication surface to secure, test and audit; passkeys are bound to the browser's origin.
2. **Start from the browser with a one-time link** – the web UI issues the same short-lived, single-use viewer ticket
   the browser viewer gets and hands it to the app through a registered URL scheme. No credentials in the app; every
   rule of the web login applies unchanged.
3. **Pairing code typed into the app** – like option 2, but the supporter copies a code by hand. Slower, and still
   needs the server address.

## Decision

- **Option 2.** The session list (and later the device list) offers *Open in desktop viewer*:
  `GET /sessions/{id}/app` (supporters, same permission check as the viewer page) issues a viewer ticket and
  redirects to
  `mkits-viewer://open?server=<origin>&session=<id>&ticket=<ticket>&devicekey=<base64url SPKI>`
  (`devicekey` only for permanent devices – the enrolled key the agent's key exchange must be signed with, exactly as
  the browser viewer gets it). The response is `no-store`. Optional, added later: `name` (the supporter's display
  name, the chat author), `endsin` (seconds until the server's maximum session duration, for the end warnings; digits
  only, at most 7 days) and `label` (the session's customer label or computer name for the window title; at most 60
  characters, no control characters). Unknown parameters are ignored, so older viewers accept newer links; a
  malformed value of a known parameter rejects the link.
- **Strict parsing** (`Common/Viewer/ViewerLaunchLink`): only this scheme and action, no user info, port, path or
  fragment, no repeated parameters, a GUID session id, a base64url ticket (≤ 100 characters), a valid ECDSA P-256
  device key, a server that is an `https` origin (`http` only for loopback development servers); at most 2048
  characters. The server builds links with the same class and falls back to the browser viewer when its public URL
  is not usable by the app.
- **Trust on first use per server:** a link can come from a hostile page or mail, so the app asks before it connects
  to a server it has not seen (host and port shown) and remembers the answer per user. The ticket only works on the
  server that issued it, so a forged link cannot connect the app to a real session elsewhere.
- **Same protocol, same code paths:** `Viewer.Core` (platform- and UI-independent) mirrors the browser's `session.ts`
  – hello as `VIEWER`, ticket authentication, a fresh ECDH key pair on every `ACTIVE` state, the device-signature
  check (`Common/Crypto/DeviceSignatures`), AES-GCM payloads with the channel check. The WebSocket transport
  (`FrameSocket`) moves from the agent core to Common and is shared.
- **One session per start:** tickets are single-use; after a connection loss the supporter reopens the session from
  the browser (the browser viewer behaves the same).
- **Platforms:** Windows (x64) and Linux (x64, arm64). The app registers the scheme for the current user only
  (Windows `HKCU\Software\Classes\mkits-viewer`, Linux a `.desktop` file with `x-scheme-handler/mkits-viewer`) – no
  administrator rights, no installer.
- **Scope of the first version:** screen and input, monitors, quality, special keys, chat, files, clipboard. Video:
  JPEG first, H.264 through platform decoders later (announced in `QualitySettings.codecs` like the browser). Remote
  shells stay in the browser viewer for now.
- **Shipping:** self-contained single-file builds (Windows `.exe`, Linux AppImage) are built in CI and offered for
  download by the server, like the agents.

## Consequences

- No new authentication path: the app never sees passwords, second factors or the web session cookie.
- The ticket appears in the app's command line for a moment (visible to the same user and administrators); it is
  single-use and expires after `Sessions:ViewerTicketLifetime` (60 s by default), so this is acceptable.
- Feature parity between the two viewers has to be maintained; both use the same error codes and texts.
- Implemented in steps: launch link, transport move and viewer core with end-to-end tests against the real agent
  core; the Avalonia app (registration, trust prompt, screen, input, chat, files, clipboard); packaging and download.
