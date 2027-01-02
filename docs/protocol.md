# Wire protocol

> Status: **implemented on the server (Phase 5, permanent devices Phase 10)**, protocol version **0.12**. Normative schema: [`proto/mkits/v0/`](../proto/mkits/v0/).
> Versioning rules: [`ProtocolVersion`](../src/Common/MKITS.SupportSuite.Common/Protocol/ProtocolVersion.cs). Serialization decision: ADR-0017. Encryption: ADR-0018.

## 1. Transport

| Endpoint | Used by | Authentication |
|---|---|---|
| `wss://<host>/ws/agent` | agents (ad-hoc and permanent) | ad-hoc: session code; permanent: device key signature |
| `wss://<host>/ws/viewer` | browser and desktop viewers | short-lived viewer ticket (from the authenticated web session) |

- WebSocket over TLS, terminated at the reverse proxy. Sub-protocol header: `Sec-WebSocket-Protocol: mkits.v0`.
- **Binary messages only.** Each WebSocket message contains exactly one Protobuf `Frame`.
- Maximum message size: **1 MiB**; a peer that sends more is disconnected. Control messages: ≤ 64 KiB. Senders therefore
  never send a `SessionPayload` above 1 MiB − 16 KiB (room for encryption and envelope): video frames are split into
  parts (§5), anything else that large is not sent (a viewer tells the supporter, e.g. for the clipboard).
- Heartbeat: server sends `Ping` every **30 s**; a peer that does not answer within **90 s** is disconnected. WebSocket-level pings are additionally enabled for proxies.
  Clients (agents, viewers) in turn treat **90 s** without a byte from the server as a lost connection – a dead NAT
  mapping or a network switch often leaves a TCP connection that fails silently for many minutes. While a session is
  open they do not wait that long: after **15 s** of silence they send a `Ping` themselves, and give the connection up
  if nothing arrives within another 15 s (browser: 20 s). The same after a change of the computer's network addresses,
  also for idle devices. Clients send a `Ping` only after `AuthResult`.
- Reconnect: agents retry after 1 s, doubling up to 1 min (permanent devices; ad-hoc sessions up to 10 s within the
  resume window); viewers after 1, 2, 5, 10 and then every 15 s, for three minutes. Every wait – also the approval poll and the wait after `NOT_AUTHORIZED`, `AUTH_FAILED` or
  `SUPERSEDED` – is a random time in its second half (`d/2` to `d`), so agents that lost the server together (a restart
  or update) do not all come back in the same second and hit the connection limit together.

## 2. Two planes

```
 Agent ◄──── control plane (plaintext to server, TLS-protected) ────► Server ◄──── control plane ────► Viewer
   │                                                                                                   │
   └──────────── session plane: SessionData frames, E2E-encrypted, routed opaquely by the server ───────┘
```

- **Control plane** – messages between a peer and the server: handshake, authentication, session management, consent, presence, errors. The server reads them.
- **Session plane** – `SessionData` frames between agent and viewer(s). Payload is AES-256-GCM ciphertext; the server only reads the routing header (`session_id`, `channel`, `sequence`).

## 3. Handshake

```
peer                                   server
 │── Hello{protocol, role, platform, ──►│
 │        version, capabilities}        │   incompatible major → Error{PROTOCOL_MISMATCH} + close
 │◄── HelloAck{server_version, ─────────│
 │        nonce, heartbeat_seconds}     │
 │── Authenticate{...} ────────────────►│   failures count for the IP ban service
 │◄── AuthResult{ok, peer_id} ──────────│
```

`Authenticate` variants:

| Variant | Peer | Content |
|---|---|---|
| `AdHocCode` | ad-hoc agent | session code, machine name, OS info |
| `DeviceSignature` | permanent agent | device id, ECDSA P-256 signature over `HelloAck.nonce` |
| `Enrollment` | new permanent agent | enrollment token, device public key, machine info |
| `ViewerTicket` | viewer | one-time ticket (60 s) issued by the server to an authorized supporter's web session – in the viewer page for the browser, in a `mkits-viewer://open?server=…&session=…&ticket=…[&devicekey=…][&name=…][&endsin=…][&label=…]` link (`GET /sessions/{id}/app`) for the desktop viewer (ADR-0032) |
| `Resume` | ad-hoc agent or viewer after a connection loss | `session_id` + the one-time `AuthResult.resume_token` of its previous connection (agents: while the session is *Suspended*; viewers: within the same time, 5 minutes at most; both also while the server still holds the old connection – that one is then dropped) |

`AuthResult.resume_token` (ad-hoc agents and, since 0.9, viewers) is replaced on every successful (re)connect; the server
stores only its hash. The token before stays valid until the peer sent its first message on the new connection: if the
`AuthResult` got lost on a bad line, the peer could otherwise never come back.

**A viewer that comes back** gets a new id, but keeps its permissions, the consent and control of mouse and
keyboard, also if a colleague in the session had it in the meantime. The server checks the user's access again, as for a ticket. It sends the agent
`ViewerLeft` for the old id and `ViewerJoined{previous_viewer_ids}` for the new one. Only agents that announce
`viewer.resume` carry the consent over; for others the customer is asked again. A refused resume (`AUTH_FAILED`) is not
final: a new ticket may work. Only a token nobody ever had counts for the IP bans.

**Permanent devices** (Phase 10):

1. *Enrollment* – the agent creates an ECDSA P-256 key pair (the private key never leaves the device) and sends `Enrollment{token, device_public_key, machine}`. On success `AuthResult.peer_id` is the new **device id** and the server closes the connection. Invalid tokens count for the IP ban service. If the connection breaks before the answer arrives, the agent repeats the enrollment with the **same key**; within a day the server then returns the same device id without counting another use of the token.
2. *Authentication* – on every connection the agent signs `HelloAck.nonce` (ECDSA P-256 / SHA-256, IEEE P1363 `r‖s`) and sends `DeviceSignature{device_id, signature, machine_name}`. Devices awaiting approval get `NOT_AUTHORIZED`, disabled or unknown devices `AUTH_FAILED`. Bad signatures of known devices count for the IP ban service; unknown device ids do not (a removed device that keeps retrying must not ban the customer's network) – the Admins' device page lists them with `machine_name`, which is not verified.
3. *Presence* – after `AuthResult` the connection stays open and idle (heartbeat only). When a supporter opens the device, the server sends `SessionAssigned{session_id, consent_policy, operator_name}` over this connection; after `SessionState{ENDED}` the device returns to idle. A newer connection of the same device replaces the older one.
4. *Connection loss during a session* – the session is *Suspended*; when the device authenticates again within the grace period it is bound to the session again (`SessionAssigned` with the same id, viewers re-key). No resume token is needed: the signature proves it is the same device. If the user ended the session on the connection that was lost, the server may not know: the agent remembers it, answers this `SessionAssigned` with `EndSession` and ignores everything else of that session until the server confirms with `SessionState` *Ended*.
Handshake timeouts: `Hello` within 10 s after the upgrade, `Authenticate` within 30 s after `HelloAck`.

## 4. Control messages (excerpt)

| Message | Direction | Purpose |
|---|---|---|
| `SessionAssigned` | server → agent | agent bound to a session; includes consent policy and whether recording is active |
| `ViewerJoined` / `ViewerLeft` | server → agent | supporter (display name, role) joined/left |
| `ConsentRequest` | server → agent | ask the end user for one viewer (`viewer_id`); agent answers `ConsentResponse{viewer_id, granted}`. A `ViewerLeft` for that viewer (or a new request for it) withdraws the question: the agent closes the dialog and answers nothing |
| `SessionState` | server → peers | state changes (see [session-lifecycle.md](session-lifecycle.md)) |
| `SessionParticipants` | server → viewer | who is in the session, their permissions, who has mouse and keyboard |
| `TakeControl` | viewer → server | take mouse and keyboard |
| `EndSession` | any → server | end with reason |
| `KeyExchange` | agent ↔ viewer (relayed) | ephemeral ECDH public keys (see §6) – relayed as control because it precedes encryption |
| `Ping` / `Pong` | both | heartbeat |
| `Error` | server → peer | code + message key (localized by the client) |

## 5. Session plane channels

| Id | Channel | Direction | Content |
|---|---|---|---|
| 1 | `VIDEO` | agent → viewer | `VideoFrame{monitor_id, codec, keyframe, timestamp_us, width, height, data, frame_sequence, part, part_count}` – H.264 Annex B, fallback JPEG; large frames in parts. Viewers read a JPEG's size from its header and drop frames larger than 16384 px on a side or 64 megapixels before decoding |
| 2 | `INPUT` | viewer → agent | `PointerEvent{monitor_id, x, y (0..65535), buttons, wheel}`, `KeyEvent{code, key, down, modifiers}`, `SpecialKey{CTRL_ALT_DEL, WIN, …}` |
| 3 | `DISPLAY` | both | `MonitorList` (on joining, and again when monitors are plugged in or out or change resolution – a viewer whose monitor is gone is switched to the primary one), `SelectMonitor`, `QualitySettings`, `FrameAck` (flow control), `InputStatus{blocked}` (agent → controlling viewer when it changes: the clicked or active window ignores its input because the program has more rights than the agent) |
| 4 | `CLIPBOARD` | both | `ClipboardText` (UTF-8, at most what fits into one message); files via channel 5 |
| 5 | `FILE` | both | `FileOffer`, `FileDecision{accepted}`, `FileChunk` (64 KiB), `FileComplete{sha256}`, `FileCancel`, `FileAck{received, saved}` |
| 6 | `CHAT` | both | `ChatMessage{author, text, timestamp}`. The agent shows a viewer's message under the server's name for that viewer (`ViewerJoined.display_name`), not under `author`, and with the arrival time. It also passes the message on to the other viewers, with that name and `from_supporter` (the relay has no key for it). `ChatNotShown{}` (agent → the viewer that wrote): no window there shows it, see below |
| 7 | `SHELL` | both | `ShellOpen{type, cols, rows, elevated}`, `ShellData`, `ShellResize`, `ShellExit{code}`, `ShellAck{received}` – `elevated` asks for administrator/root rights (ADR-0028); refused with code -1 if the agent cannot elevate |

**Routing rules (enforced by the relay):**

- Viewers can send `SessionData` and `KeyExchange` only after the customer granted consent for them; earlier frames are dropped.
- Ad-hoc agents check this themselves: they answer a `KeyExchange` only for a viewer the customer allowed in the agent's own consent dialog (kept across a resume of the same session). When the viewer leaves, the consent is kept for 10 minutes, and only for a `ViewerJoined` that names the old id in `previous_viewer_ids`, has the same display name and no additional permission. Permanent agents follow the group's consent policy, which only the server knows.
- The relay overwrites `viewer_id` on frames from viewers with the sender's real id (no spoofing).
- `SessionData` from the agent with an empty `viewer_id` goes to all granted viewers, otherwise to that viewer only.
- Channel `INPUT` is accepted only from the controlling viewer – the first granted one with *control*, until another one takes it with `TakeControl` (also from a colleague, without asking: one who is away would block the session). A further window of the supporter who has it gets it at once. When a viewer leaves, it passes on. The agent releases keys and buttons another viewer still holds as soon as input of the new one arrives.
- `SessionParticipants` tells every granted viewer who else is in the session, what each may do and who has the control, whenever that changes. A viewer that joins a running session gets `AWAITING_CONSENT` as its state until the customer allowed it.
- At most 5 viewers per session.
- **Permissions** (permanent devices, per device group): a viewer may only send *and* receive on channels it has the permission for – `VIDEO`/`DISPLAY`/`CHAT`: *view*, `INPUT`: *control*, `CLIPBOARD`: *clipboard*, `FILE`: *files*, `SHELL`: *shell*; unknown channels need all permissions. Administrator shells (`elevated`, and every shell of the Linux service) additionally need *shell_admin*, checked by the agent (ADR-0029). The relay only needs the plaintext channel header for this; the agent rejects payloads that do not match their channel, so a viewer cannot smuggle a payload through another channel. Ad-hoc sessions grant all permissions to the owner and Admins. `ViewerJoined.permissions` and `ConsentRequest.requested_permissions` tell the agent what a viewer may do.
- **Consent policy** (`SessionAssigned.consent_policy`): *ask* → `ConsentRequest` per viewer; *notify* → no question, the agent shows a visible banner; *silent* → no question, no banner. Ad-hoc sessions always ask.

**Codec (ADR-0027):** `QualitySettings.codecs` lists the codecs the viewer decodes (most preferred first; empty = JPEG
only). The agent uses the first one it can stream (e.g. H.264, one encoder per viewer, keyframe first) or JPEG. Re-sending
`QualitySettings` asks for a keyframe; a viewer does so after a gap in `frame_sequence` or a decoder error and drops
delta frames until the next keyframe.

**Large video frames:** an image above 768 KiB (a 4K JPEG, a busy keyframe) is sent as `part_count` > 1 consecutive
`VideoFrame`s with `part` 0, 1, …, each carrying the next 768 KiB of `data` and otherwise the same fields; at most 32
parts (larger images are skipped). The viewer joins them and handles the result as one frame. A frame with a missing or
out-of-order part (the relay may drop video under load) is discarded – the next frame shows a gap in `frame_sequence`.

**File transfer:** the sender offers a file (`FileOffer`); content follows only after `FileDecision{accepted: true}`
from the receiver, unanswered within two minutes counts as no (on both sides: the receiver withdraws its question after
110 seconds – a little earlier, so an answer given at the last moment still arrives while the sender waits – and a late
"accept" cannot start a transfer the sender gave up on; the same holds when the sender withdraws the offer with
`FileCancel` or leaves while the receiver is still asking). A receiver has at most three open questions and incoming
transfers together; further offers are declined without asking – by agents with `FileCancel{reason: "busy"}`, as the files are often
those of another supporter. An agent that offers a file to several viewers sends it to each as soon as that one accepted. A receiver that accepted but cannot create the file
answers with `FileCancel{reason}` instead of a decision at once: `io` (folder not writable) or `disk_full` (it reserves
the space for the whole file first). Senders treat both as a "no". The Android agent does not reserve space yet: it
answers `accepted: false`, and a full disk shows as `io` while the file is written. Either side may send `FileCancel{reason}` at any time –
also after accepting (e.g. `io` or `disk_full` when the receiver cannot store the file, `checksum`, `invalid_chunk`); the sender then
stops streaming and does not send `FileComplete`. After `FileComplete` the receiver answers with
`FileAck{saved: true}` once the checksum matched and the file has its final name (a free name: an existing file or
folder of that name is never replaced), or with `FileCancel` (`checksum`, `io`); only then does the sender report the
file as sent. A sender waits 30 s for that answer and otherwise counts the file as sent (receivers before 0.8 never
confirm). A transfer also ends when the other side leaves or the keys are
renewed (`connection`): partly received files are deleted, open questions count as declined, nothing is resumed.

**Flow control (files):** the receiver acknowledges every stored chunk with `FileAck{transfer_id, received}` (bytes
stored so far). The sender keeps at most **2 MiB** unacknowledged, less on a slow link (see *Slow links*), and waits
otherwise; without an acknowledgment for
60 s it gives up and sends `FileCancel{reason: "timeout"}`. Without this, a sender on a faster link than the receiver
fills the relay's queue for the receiver until the relay disconnects it (16 MiB, see below).

**Flow control (shells):** the viewer acknowledges terminal output once its terminal has processed it, with
`ShellAck{shell_id, received}` (bytes so far, in steps of 64 KiB – a larger step could stop the output for ever). The
agent reads the shell's output only while less than **80 to 512 KiB**, depending on the link, are unacknowledged;
otherwise the shell waits (as over SSH). There is no timeout – the shell is closed
when the viewer closes it or leaves. Input waits in the agent while the shell does not read it; more than 8 MiB of it
ends the shell with code **129**. The exit code is also sent when a program started in the background keeps the terminal
open: two seconds after the last output, or after 512 KiB more. This remainder does not wait for acknowledgments.

**Shells and transfers in the user's session (installed agents):** when the agent's process in the user's session goes
away during a session (the user logged off, it crashed), the service reports its open shells as ended with code
**129** (128 + SIGHUP, "hung up") and its file transfers as `FileCancel{reason: "io"}`. Without a process in the user's
session, `ShellOpen` is answered with code -1, `FileOffer` with `FileCancel{reason: "no_user"}` and `ChatMessage` with
`ChatNotShown{}` – once per viewer until there is such a process again. The other viewers get the message all the same. That
process has only the user's rights: the service removes `from_supporter` from its messages.

**Flow control (video):** the viewer acknowledges every frame with `FrameAck{sequence}` – also one it cannot decode or does not show (acknowledgements are cumulative). The agent keeps at most **N = 3** unacknowledged frames in flight (one until the first acknowledgement, fewer on a slow link) and skips capture otherwise; a full window without any acknowledgement for 15 s counts as lost, and the agent continues with a keyframe; after a skip it sends the next frame as a keyframe if the gap exceeded 1 s. The relay additionally drops video frames (never other channels) for a peer whose send queue exceeds 4 MiB, and disconnects a peer whose queue exceeds 16 MiB (it cannot keep up).

**Slow links:** all channels share one connection, and everything waits behind what was sent before. Senders therefore
compare the time an acknowledgment takes with the shortest one seen (`AdaptiveWindow`, `FramePacing`):

- *Files and shells:* the window grows while nothing waits and shrinks when data waits for more than 300 ms. Files go in
  chunks of 16 KiB while the window is below 128 KiB. Every 30 s without a new shortest time the window closes until the
  link has been measured again.
- *Video:* fewer frames in flight when they wait for more than 300 ms, one when a frame takes more than a second. JPEG
  images are sent in lower quality (down to 42 %) when one alone takes more than 700 ms. Once the screen has been still
  for a second – on a slow link four times as long as the last frame took – the agent sends it once in full quality. An
  unchanged image is repeated every 30 s only. H.264 keeps its bit rate: its encoder gets no new images while a frame is
  on the way.

The receivers only acknowledge; nothing about the link is negotiated. The Android agent still uses fixed windows.

**Input coordinates** are normalized to `0..65535` per monitor, so viewer scaling never needs agent-side knowledge.

**Keyboard:** `code` is the physical key (W3C `KeyboardEvent.code`, e.g. `KeyA`), `key` the produced character. The agent injects scan codes for `code` by default; text mode (unicode injection of `key`, at most 4096 characters, `\n` and `\t` as the Enter and Tab keys) is what the viewers' *Type clipboard* sends – for login screens and prompts that take no pasted text.

**Held keys and buttons:** a viewer that loses focus (another window or tab, Alt+Tab) or the pointer capture never sees the matching release, so it sends a release (`KeyEvent{down=false}`, `PointerEvent{buttons=0}`) for everything it reported as pressed. A lost pointer capture releases only the buttons, never a held modifier. The agent ignores releases of keys it does not hold, and releases everything a viewer holds when that viewer leaves.

## 6. End-to-end encryption

> Reference implementation: [`Common/Crypto/SessionCrypto.cs`](../src/Common/MKITS.SupportSuite.Common/Crypto/SessionCrypto.cs) (used by agents and the desktop viewer; the browser viewer mirrors it with WebCrypto). The shared secret is the raw ECDH x-coordinate (= WebCrypto `deriveBits`). In the HKDF `info` and the security-code input, concatenations (`||`) are length-prefixed (4-byte big-endian length before each part). The AES-GCM nonce (`channel` u32 BE ‖ `sequence` u64 BE, 12 bytes) and associated data (UTF-8 `session_id` ‖ `channel` u32 BE ‖ `sequence` u64 BE) are plain fixed-width concatenations without prefixes. The security code is `uint32_be(SHA-256("mkits/v0/sas" || session_id || agent_pub || viewer_pub)[0..4]) mod 10^6`, shown as `123 456`.

1. After consent was granted, the **viewer** generates an **ephemeral ECDH P-256** key pair and sends its public key in `KeyExchange`; the agent answers with its own ephemeral key (relayed by the server, which stamps `viewer_id`). A new `KeyExchange` from the viewer replaces the keys (rekeying, reconnect). Viewers start a new key exchange on **every** `SessionState{ACTIVE}` they receive; the server sends it when consent is granted and again after the agent resumed (the agent loses its keys with the connection).
2. Both derive `shared = ECDH(own_private, peer_public)` and run **HKDF-SHA256** with `salt = session_id` and `info = "mkits/v0/e2e" || agent_pub || viewer_pub` to obtain two 256-bit keys: `key_agent_to_viewer`, `key_viewer_to_agent`.
3. Each `SessionData` payload is encrypted with **AES-256-GCM**. Nonce (96 bit) = `channel (32 bit) || sequence (64 bit)`; sequence numbers are per direction and channel and must strictly increase (replay protection). Associated data = `session_id || channel || sequence`.
4. **Fingerprint (SAS):** both sides display a 6-digit code derived from `SHA-256(transcript)`. Supporter and customer can compare it by phone to rule out a man-in-the-middle by a compromised server.
5. **Permanent agents** additionally sign their ephemeral key with their long-term device key (`KeyExchange.device_signature`, ECDSA P-256 / SHA-256, IEEE P1363); the viewer verifies it against the device key registered at enrollment (the viewer page embeds it as `data-device-key`) and refuses the session plane with `DEVICE_SIGNATURE_INVALID` otherwise. This binds the E2E keys to the enrolled device – a relay that swaps keys is detected as long as the server that stored the device key was not compromised at enrollment time.
6. Rekeying: every (re)connect and every `SessionState{ACTIVE}` starts a new key exchange; within a connection the 64-bit sequence numbers never run out in practice (a session lasts at most `MaxDuration`, 8 h by default), and an exhausted sequence space refuses to encrypt rather than reuse a nonce.

7. **Recordings** (ADR-0031, reference: [`Common/Crypto/RecordingCrypto.cs`](../src/Common/MKITS.SupportSuite.Common/Crypto/RecordingCrypto.cs)): when `SessionAssigned.recording` is set, the agent creates an ephemeral ECDH P-256 key and a 32-byte random salt and derives `key = HKDF-SHA256(ECDH(agent_eph, server_recording_pub), salt, info = "mkits/v0/recording" || session_id || key_id || agent_pub || server_pub)` (length-prefixed as above). Each serialized `RecordingEntry` (`recording.proto`) is sealed with AES-256-GCM, nonce `0 (u32) ‖ sequence (u64 BE)`, associated data `session_id ‖ sequence (u64 BE)`, sequence 1, 2, 3 …, and sent to the server in `Frame.recording_data` (`RecordingData`; the first one carries `RecordingHeader`). The server never forwards it.

P-256 is chosen over X25519 because it is available in WebCrypto in all supported browsers, in .NET on every platform and on Android 10+.

## 7. Errors

`Error.code` values (stable, English identifiers; UI text via localization): `PROTOCOL_MISMATCH`, `AUTH_FAILED`, `IP_BLOCKED`, `CODE_INVALID`, `CODE_EXPIRED`, `CODE_USED` (the code was valid, but a client already connected with it – usually the client was started twice; unlike `CODE_INVALID` it does not count toward an IP ban), `SESSION_ENDED`, `CONSENT_DENIED`, `NOT_AUTHORIZED`, `RATE_LIMITED`, `MESSAGE_TOO_LARGE`, `INTERNAL`, `RECORDING_UNSUPPORTED` (a required recording, but the agent does not announce `recording.v0`), `SUPERSEDED` (to a permanent device's older connection when the same device connects again; the agent waits five minutes before reconnecting, so two machines with one identity do not push each other out every second), `ACCESS_REVOKED` (to a viewer the server removes because an Admin disabled the user, took the Admin role or reduced a group permission during the session; the agent gets `ViewerLeft`), `LOGIN_ENDED` (the same, because the login the viewer was opened with ended: logged out, or the password, role or second factor was changed; also when joining with a ticket of such a login).

## 8. Compatibility rules

- Unknown fields are ignored (Protobuf default) – allows adding fields in minor versions.
- Unknown message types and channels are ignored and logged at debug level.
- Version history: **0.1** initial schema; **0.2** adds `Authenticate.resume`, `AuthResult.resume_token`, `ConsentRequest.viewer_id`, `ConsentResponse.viewer_id`; **0.3** adds `ViewerJoined.permissions` and implements enrollment, device signatures and presence on the server; **0.4** adds `SessionAssigned.recording_key`, `Frame.recording_data` (`RecordingData`, `RecordingHeader`) and `recording.proto` (ADR-0031; capability `recording.v0`); **0.5** adds `VideoFrame.part` and `VideoFrame.part_count` (large frames in parts); **0.6** adds `FileAck` (flow control for files); **0.7** adds `ShellAck` (flow control for terminal output); **0.8** adds `FileAck.saved` (a file counts as sent only once
the receiver stored it); **0.9** adds `ViewerJoined.previous_viewer_ids` and resume tokens for viewers (capability `viewer.resume` of the agents); **0.10** adds `SessionParticipants` and `TakeControl`; **0.11** adds `ChatMessage.from_supporter`, `ChatNotShown` and the reasons `busy` and `no_user` of `FileCancel`; **0.12** adds `DeviceSignature.machine_name`.
- Peers announce optional features in `Hello.capabilities` (e.g. `video.h264`, `video.jpeg`, `shell.conpty`, `clipboard.files`); features are only used if both sides announce them.
