# ADR-0031: Session recording – contents, keys, transport and playback

- **Status:** Accepted
- **Date:** 2026-12-05

## Context

ADR-0018 decided *who* records: the agent, encrypted to a server recording key, only when recording is active and
announced. Still open were the contents, the cryptography, how chunks reach the server, how they are stored and how
Admins play them back – with three constraints: the relay must not learn anything about non-recorded sessions, a
supporter must not be able to suppress a required recording, and agents of different versions must keep working.

## Options considered

1. **Record the H.264 streams the viewers get** – no extra encoding, but streams are per viewer, start and stop with
   viewers, and depend on WebCodecs for playback; a gap breaks everything until the next keyframe.
2. **Still images (JPEG) at a low rate plus events** – a separate, simple recorder independent of viewers; robust
   against gaps (every image stands alone); larger than video for busy screens, but support sessions are mostly
   static.
3. **Upload over HTTPS** – a second authentication path and token for the agent.
4. **Upload over the existing agent WebSocket** – already authenticated and bound to the session; the server's
   flow control and size limits apply.

## Decision

- **Contents** (`proto/mkits/v0/recording.proto`): `RecordingEntry` with a time offset and one of: a JPEG still of the
  screen (`RecordedScreen`, at most 2 per second, only when the image changed, refreshed every 10 s; quality 50, lowered
  for busy high-resolution screens so a still stays within one relay message – too large even at quality 10: skipped;
  any entry above that limit is dropped before sealing), chat messages in
  both directions, file transfers (name, size, direction – never the content), and events (viewer joined/left, shell
  and admin shell opened, end). Keystrokes and shell contents are not recorded.
- **Keys:** the server keeps ECDH P-256 recording key pairs in `/data/keys/recording/` (created on first use, the key
  id is derived from the public key; old keys stay for playback). `SessionAssigned.recording_key` carries the current
  public key to the agent.
- **Cryptography** (`Common/Crypto/RecordingCrypto.cs`): per recording an ephemeral ECDH P-256 key and a 32-byte
  random salt; `HKDF-SHA256(ECDH, salt, info = "mkits/v0/recording" || session_id || key_id || agent_pub ||
  server_pub)` → AES-256-GCM key; each entry sealed with nonce `0 (u32) ‖ sequence (u64 BE)` and associated data
  `session_id ‖ sequence`; sequence 1, 2, 3 … The relay sees only sizes and timing.
- **Transport:** `Frame.recording_data` from the agent to the server, never forwarded; the first chunk carries the
  `RecordingHeader` (key id, ephemeral public key, salt). The server accepts chunks only from the session's agent,
  only while recording is active, with strictly increasing sequence numbers and within a per-session size limit.
- **Storage:** one file per recording under `/data/recordings/`, the chunks as received (length-prefixed); the
  database row holds session, key id, size and expiry. Retention (default 30 days) deletes old recordings. If storing
  fails (disk full, database unavailable) the recording ends there and – if it had started – is marked truncated; as at the size limit, the
  session is not ended (a required recording only guarantees that a capable agent records, not the server's disk).
- **Policy:** per device group `Off`, `Optional` (the supporter decides when connecting) or `Required`; ad-hoc sessions
  follow a server setting with the same values. Agents announce `recording.v0` in `Hello.capabilities`: a session with
  a required recording is refused for agents without it; optional recording is then switched off.
- **Transparency:** recording status is in `SessionAssigned`, shown in the consent dialog and the agent's banner,
  and in the viewer.
- **Playback:** Admins only, in the web UI; the server decrypts on request and serves the entries to a player (still
  images in time, chat and event list beside them). Every playback and deletion is audited.

## Consequences

- Non-recorded sessions keep full E2E protection; recorded sessions are readable by the server operator, by design
  and announced.
- The recorder captures its own stills (one extra JPEG encode at ≤ 2 frames/s) instead of reusing viewer streams.
- Implemented in steps: protocol and cryptography; server (keys, policy, storage, retention, list); agents (recorder,
  capability, consent and banner texts); playback page.
