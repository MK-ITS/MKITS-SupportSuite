# MKITS.SupportSuite.Agent.Core

Platform-independent agent logic. Platform projects (Windows, Linux) and later the Android port provide the UI and
the device integrations; everything protocol-related lives here. The WebSocket transport (`FrameSocket`, `IWebSocketConnector`) is in
Common (`Transport`), shared with the native viewer.

| Folder / type | Purpose |
|---|---|
| `Sessions/AgentSession` | ad-hoc: handshake, authentication with the code, resume after a connection loss |
| `Sessions/SessionEngine` | shared by both modes: viewers and their permissions, consent, E2E key exchange per supporter, decrypt + dispatch |
| `Devices/DeviceAgent` | permanent: enrollment, device-key authentication, idle presence, sessions over the presence connection, reconnect with backoff |
| `Bridge/UserSessionBridge`, `BridgeClient`, `BridgeProtocol` | split agent: the service keeps connection and keys, a process in the user's session runs chat/clipboard/files/shell with the user's rights |
| `Devices/DeviceIdentity`, `IDeviceIdentityStore`, `FileDeviceIdentityStore` | device id + ECDSA P-256 key; the platform protects the private key (DPAPI / file mode 0600) |
| `Sessions/IAgentUserInterface` | implemented by the platform UI: consent dialog, status/banner, supporters, security code |
| `Sessions/ISessionChannelHandler` | implemented per feature; receives decrypted payloads, `OnViewerReadyAsync` after the key exchange, `OnViewerGone` |
| `Features/ScreenStreamer` + `IScreenSource` | screen streaming with flow control (≤ 3 frames in flight; fewer, and smaller JPEG images, on a slow link: `FramePacing`), change detection, per-viewer fps/quality/monitor |
| `Features/InputHandler` + `IInputInjector` | normalized coordinates → desktop pixels, button transitions, stuck-key release |
| `Features/QueuedInput` | wraps `InputHandler` on every platform: input is carried out in order outside the receive loop; overtaken mouse movements are left out, long text is typed in pieces and stops when the viewer leaves |
| `Features/ClipboardHandler` + `IClipboard` | text both ways, no echo, current content is not pushed to a new supporter |
| `Features/ChatHandler` + `IChatPresenter` | chat with length limits; local arrival time is displayed |
| `Recording/SessionRecorder` | session recording when the server asks (ADR-0031): stills of the primary monitor (≤ 2/s, when changed), chat, file offers, viewers and shells as events – sealed to the server's recording key, sent in order, dropped instead of blocking; capability `recording.v0`; `IAgentUserInterface.OnRecordingChanged` and `ConsentPrompt.Recording` tell the user; stills come from the handlers' `IRecordingStillSource`s (`RecordingStills.From`: the screen streamer, also inside a `SwitchableHandler`, and `UserSessionBridge` when the desktop is in the user's session) |
| `Logging/LineLoggerProvider`, `AgentLogMessages` | the agents' log (7.2): one line per entry for a platform sink (file / journal), level from the configuration; what the core logs – never secrets |

Rules:

- No platform APIs here (no P/Invoke, no Windows/Linux packages).
- Everything from the network is hostile: payloads are only accepted after decryption, replay check and a channel/payload match (`PayloadChannels.Matches`).
- The consent dialog never blocks the receive loop; the server enforces the timeout.
- Viewer permissions (`ViewerJoined.permissions`) are enforced here as well as on the relay, in both directions (`ChannelPermissions`).

Unit tests: `tests/MKITS.SupportSuite.Agent.Core.Tests`. End-to-end tests: `tests/MKITS.SupportSuite.Server.Tests/Features/AgentEndToEndTests.cs`.
