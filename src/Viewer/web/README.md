# Browser viewer (`src/Viewer/web`)

The supporter's side of a session in the browser. TypeScript, no framework; protocol code generated from
`proto/` with Protobuf-ES (ADR-0017); end-to-end crypto with WebCrypto.

| File | Purpose |
|---|---|
| `src/crypto.ts` | ECDH P-256 → HKDF-SHA256 → AES-256-GCM, replay protection, security code – byte-compatible with `Common/Crypto/SessionCrypto.cs` |
| `src/session.ts` | `ViewerSession`: WebSocket handshake with the one-time ticket, key exchange on every `ACTIVE`, encrypted send/receive in order |
| `src/reconnect.ts` | `Reconnector`: new connection after a loss (resume token, otherwise a fresh ticket), growing waits, at once when the browser is back online |
| `src/display.ts` | canvas rendering (JPEG, H.264 via `video.ts`), codec announcement, quality presets (`qualityFor`, one frame a second while the tab is hidden), frame acks, pointer/keyboard → input payloads (letterbox-aware) |
| `src/video.ts` | WebCodecs H.264: codec string from the SPS, decoder lifecycle, gap/decoder-error handling with keyframe requests (ADR-0027) |
| `src/frames.ts`, `src/jpeg.ts` | reassembling video frames from parts; JPEG size check before decoding |
| `src/wheel.ts` | wheel deltas → notches (a touchpad scrolls by distance, not by event count) |
| `src/fullscreen.ts` | full screen; Keyboard Lock (Chromium) sends Alt+Tab, the Windows key, Ctrl+W … to the customer |
| `src/files.ts`, `src/sha256.ts` | file transfer both ways (offers, acks, checksums, limits), failure texts |
| `src/terminal.ts` | remote terminals (xterm.js), output acks, large pastes split for the agent |
| `src/chat.ts`, `src/unread.ts` | bounded chat log; unread count in the tab title while hidden |
| `src/text.ts`, `src/confirm.ts` | placeholders filled in one pass, file sizes; buttons that ask for a second click (*End session*) |
| `src/main.ts` | wiring for the page `/sessions/{id}/view` (rendered by the server: `Features/Relay/ViewerPage.cs`); quality and 1:1 view are remembered in `localStorage` (best effort); drag and drop of files |
| `test/` | vitest tests; `generate-test-vector.mjs` created `proto/testvectors/e2e-v0.json` (checked by C# too) |

```bash
npm ci
npm test         # generates src/gen, runs vitest
npm run build    # type check + bundle → src/Server/MKITS.SupportSuite.Server/wwwroot/viewer/viewer.js
```

Rules: never use `innerHTML` with remote data (chat, monitor names); no inline scripts (CSP `script-src 'self'`);
all texts come from the server (`SharedResource` EN/DE) – rendered into the page or via the JSON block `#viewer-texts`.
