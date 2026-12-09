# Android agent (Phase 12)

Native Kotlin app for Android 10+ (ADR-0012, structure in ADR-0033): the customer side of a support session, like the
Windows and Linux clients. Distributed as an APK from the MKITS server (signed APK and download: 12.5).

| Module | Purpose |
|---|---|
| `core` | plain Kotlin/JVM, tested without a device: the wire protocol generated from `/proto` (Java lite), `crypto/SessionCrypto` (ECDH P-256, HKDF-SHA256, AES-256-GCM, security code – byte-compatible with C# and the browser, checked against `proto/testvectors/e2e-v0.json`), `transport` (OkHttp WebSocket, one frame per message), `session/AgentSession` (handshake, session code, consent per supporter, key exchange per supporter, payloads checked against channel and permissions), feature handlers (`ChatHandler`) |
| `app` | the Android app: code entry, consent dialog, status, supporters with security codes, chat, *End session*; `SupportService` runs the session as a foreground service with a permanent notification. Texts in `res/values` (EN) and `res/values-de` (DE) |

Build and test (JDK 17 or newer, Android SDK; Gradle 9.6, Android Gradle plugin 9.5 with its built-in Kotlin support, all
versions in `gradle/libs.versions.toml`; CI job *Android agent*):

```bash
cd android
./gradlew :core:test :app:lintDebug :app:assembleDebug   # APK: app/build/outputs/apk/debug/app-debug.apk
```

Status of Phase 12: 12.1 done – ad-hoc session with consent, keys per supporter, chat, and reconnect with the one-time
resume token after a lost connection (mobile networks). 12.2 step 1: screen sharing – after the customer's consent,
Android's own capture dialog follows (whole screen only); the app mirrors the screen with MediaProjection into an
`ImageReader` (`ScreenCapture`, long side ≤ 1600 px, follows rotation) and `core/screen/ScreenStreamer` sends JPEG
frames with flow control (≤ 3 unacknowledged frames, unchanged images skipped). The customer sees "screen shared" in
the app and the notification and can stop it in Android's status bar; "Share screen" starts it again. 12.2 step 2: H.264
(ADR-0027) – viewers that decode it get their own `H264Encoder` (MediaCodec, fed through its input surface, SPS/PPS
with every keyframe, a new encoder for a keyframe); at most two streams, further supporters and devices without an
encoder get JPEG. 12.3: input – `core/input/TouchInputHandler` turns mouse and keyboard into touch input (the left
button is a finger: one stroke from press to release, handed over on release with its real timing, so taps, long
presses and swipes work and nothing stays pressed when a supporter leaves; right/back button = Back, middle = Home,
wheel = swipe, characters and Ctrl+A/C/X/V go into the focused text field). The app's `ControlService` is an
accessibility service the customer switches on in Android's settings (the app shows whether it is on and links
there); it performs gestures and text actions only for a running session and reads no screen content except the
focused text field. 12.4: files and clipboard – `core/files/FileTransferHandler` with the same rules as the C#
agents (sanitized names, opaque ids, chunks in order, SHA-256, at most three incoming, a question per file that
counts as "no" after two minutes); received files are written to *Downloads/MKITS Support* through MediaStore as
pending and published only after the checksum matched; *Send file* uses Android's document picker, and each
supporter with the *files* permission decides. `core/clipboard/ClipboardHandler` puts a supporter's text on the
clipboard; the phone's clipboard goes out only when the customer taps *Send clipboard* (Android lets an app read it
only while it is in front – nothing is polled). Next: signed APK and download from the server (12.5).

Known OS limitations (consent per session, the Accessibility Service must be enabled once): ADR-0012.

Rules: the same as for the other agents – never grant consent without the customer's answer, the notification is
always visible while a session runs, everything from the network is hostile (frames size-limited and parsed
defensively, payloads checked against channel and permissions), texts in EN and DE, a license header in every file.
