# Native desktop viewer (Phase 13.1)

C# / Avalonia application for supporters, speaking the same protocol as the browser viewer (ADR-0003). It is started
from the browser with a one-time `mkits-viewer://` link (ADR-0032) – no login in the app. Platforms: Windows and Linux.

| Project | Purpose |
|---|---|
| `MKITS.SupportSuite.Viewer.Core` | platform- and UI-independent: `Sessions/ViewerSession` (handshake with the viewer ticket, E2E key exchange on every `ACTIVE` state, device-signature check for permanent devices, encrypted payloads in both directions, channel check), `IViewerSessionEvents` for the UI, `ViewerErrors` (same codes as the browser viewer) |
| `MKITS.SupportSuite.Viewer.Core` – `Input/InputMapping`, `Display/QualityPresets` | the browser viewer's input and quality rules (W3C key codes from Avalonia's `PhysicalKey`, button and modifier bits, letterbox and coordinate mapping, wheel notches) |
| `MKITS.SupportSuite.Viewer.Core` – `Trust/TrustedServerStore`, `Registration/SchemeRegistration` | servers the user trusted (JSON per user); the `mkits-viewer` link handler for the current user (Windows `HKCU\Software\Classes`, Linux desktop entry) |
| `MKITS.SupportSuite.Viewer.Desktop` (`mkits-viewer`) | the Avalonia app (code only, no XAML): registers the link handler on every start, asks before connecting to a new server, then the session window – screen (JPEG; one frame a second while minimized), mouse, wheel (touchpads by distance) and keyboard, monitors, quality, full screen, special keys, chat (unread count in the title while in the background), clipboard (send / copy the customer's, as in the browser), files in both directions (also by dragging them onto the window; received files go to *Downloads* after a question), *End session* with a confirming second click |
| `MKITS.SupportSuite.Viewer.Core` – `Files/FileTransfers` | the supporter's side of file transfers: accept only after asking, sanitized names, chunks in order and within the announced size, SHA-256 checked, `.mkits-part` until verified, never overwrite (`Common/Files/TransferFiles`, shared with the agents) |

Running from source: `dotnet run --project src/Viewer/desktop/MKITS.SupportSuite.Viewer.Desktop` registers the handler
(pointing at the build output) and shows how sessions are opened; then use *Desktop viewer* in the web UI.

Packaging: a self-contained single-file `mkits-viewer.exe` (Windows x64) and AppImages for x86_64 and arm64 are built in
CI and in the server image (`/app/agents/<platform>/MKITS-Viewer.*`, overridable in `/data/agents`), offered to supporters
at `/downloads/viewer/{windows-x64|linux-x64|linux-arm64}` and attached to releases. AppImage build:

```bash
APP=viewer deploy/linux/build-appimage.sh artifacts/linux            # TARGET_ARCH=arm64 for 64-bit ARM
```

Shared with the rest of the suite (Common): `Viewer/ViewerLaunchLink` (the link the server builds and the app parses),
`Transport/FrameSocket`, `Crypto/SessionCrypto` and `Crypto/DeviceSignatures`.

Tests: `ViewerSession` runs against the real relay and the real agent cores in
`tests/MKITS.SupportSuite.Server.Tests/Features/NativeViewerEndToEndTests.cs`; the link parser and the signature check
are covered in the Common tests, input mapping, presets, trust store, registration and file transfers in
`tests/MKITS.SupportSuite.Viewer.Core.Tests`.

Rules:

- Everything from the network is hostile – the same checks as the browser viewer (`session.ts`); keep both in sync.
- A launch link can come from anywhere: parse it strictly, never connect to an unknown server without asking.
- Never log tickets, keys, security codes or payload contents.
