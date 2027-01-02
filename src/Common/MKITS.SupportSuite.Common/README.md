# MKITS.SupportSuite.Common

Code shared by the server, the agents and the native viewer. No dependencies on ASP.NET Core or a platform.

| Folder | Content |
|---|---|
| `Protocol` | C# types generated from [`/proto`](../../../proto) at build time (ADR-0017), `FrameCodec` (size-limited framing), `PayloadChannels` (which payload belongs to which channel), `ChannelPermissions` (permission per channel, wire names), `ErrorCodes`, `ProtocolVersion` |
| `Crypto` | `SessionCrypto`: ECDH P-256 key agreement, HKDF, AES-256-GCM per channel and direction with replay protection, security code (ADR-0018), `DeviceSignatures` (viewers check the enrolled device's signature over the agent's ephemeral key); checked against the shared test vector `proto/testvectors/e2e-v0.json`, which the browser viewer uses too |
| `Transport` | `FrameSocket` (one frame per WebSocket message, serialized sends, notices dead connections), `NetworkWatch`, `IWebSocketConnector` (`ClientWebSocketConnector` in production, a test-server connector in tests) – used by the agents and the native viewer |
| `Viewer` | `ViewerLaunchLink`: the `mkits-viewer://` link that starts the native viewer (ADR-0032) – built by the server, parsed and validated by the viewer |
| `Files` | `TransferFiles`: rules for received files shared by the agents and the native viewer – name sanitizing, transfer ids, chunk and size limits, never overwriting |
| `Imaging` | `JpegHeader`: reads a JPEG's size from its header without decoding (limits against decompression bombs) – used by the native viewer and for recording stills the agent service gets from the user's session |
| `Text` | `DisplayText`: cleans text another party reports (machine and OS names) – no control or format characters, cut without splitting a character |
| `Sessions` | session code format, ad-hoc client file names (code and host in the name) |
| `ProductInfo.cs` | product name and version |

Wire format and channel rules: [docs/protocol.md](../../../docs/protocol.md). Changing the protocol: [docs/extending.md](../../../docs/extending.md#a-session-feature-new-payload-between-viewer-and-agent).
