# Native desktop viewer (Phase 13.1)

C# / Avalonia application for supporters, speaking the same protocol as the browser viewer (ADR-0003). It is started
from the browser with a one-time `mkits-viewer://` link (ADR-0032) – no login in the app. Platforms: Windows and Linux.

| Project | Purpose |
|---|---|
| `MKITS.SupportSuite.Viewer.Core` | platform- and UI-independent: `Sessions/ViewerSession` (handshake with the viewer ticket, E2E key exchange on every `ACTIVE` state, device-signature check for permanent devices, encrypted payloads in both directions, channel check), `IViewerSessionEvents` for the UI, `ViewerErrors` (same codes as the browser viewer) |
| `MKITS.SupportSuite.Viewer.Desktop` | the Avalonia app (planned): URL scheme registration per user, trust prompt per server, screen, input, chat, files, clipboard |

Shared with the rest of the suite (Common): `Viewer/ViewerLaunchLink` (the link the server builds and the app parses),
`Transport/FrameSocket`, `Crypto/SessionCrypto` and `Crypto/DeviceSignatures`.

Tests: `ViewerSession` runs against the real relay and the real agent cores in
`tests/MKITS.SupportSuite.Server.Tests/Features/NativeViewerEndToEndTests.cs`; the link parser and the signature check
are covered in the Common tests.

Rules:

- Everything from the network is hostile – the same checks as the browser viewer (`session.ts`); keep both in sync.
- A launch link can come from anywhere: parse it strictly, never connect to an unknown server without asking.
- Never log tickets, keys, security codes or payload contents.
