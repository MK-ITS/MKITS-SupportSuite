# ADR-0033: Android agent – project structure, libraries and first scope

- **Status:** Accepted
- **Date:** 2026-12-06

## Context

ADR-0012 decided on a native Kotlin app for Android 10+, distributed as an APK from the own server. Open were the
build, how the shared protocol and the end-to-end crypto get to Kotlin, which libraries the app may use, and what the
first version does. Constraints: everything AGPL-compatible, the protocol defined once in `/proto`, crypto
byte-compatible with C# and the browser (shared test vector), testable in CI without devices or emulators.

## Decision

- **Gradle project in `android/`** (wrapper, version catalog `gradle/libs.versions.toml`, Dependabot) with two modules:
  - `core` – plain Kotlin/JVM: generated protocol, end-to-end crypto, WebSocket transport, the agent session and the
    channel handlers. Tested with `kotlin.test` on TestNG in CI on the JVM, including the shared vector
    `proto/testvectors/e2e-v0.json` and a scripted server.
  - `app` – the Android application: screen, foreground service, notification, later screen capture and input.
- **Protocol:** generated from `/proto` by the protobuf Gradle plugin (Java *lite* runtime, made for Android); the
  `.proto` files get `java_package` / `java_multiple_files` options (no effect on C# or TypeScript).
- **Crypto:** the platform's JCA (ECDH P-256, HKDF-SHA256 on `HmacSHA256`, AES-256-GCM) – no extra crypto library.
- **Libraries:** OkHttp (WebSocket), kotlinx.coroutines, protobuf-javalite – all Apache-2.0/BSD. The app uses no
  AndroidX libraries itself; the UI is built in code on the platform widgets. (Since OkHttp 5, its Android variant
  brings three small AndroidX libraries – annotation, startup, tracing, Apache-2.0 – so `android.useAndroidX` is on.)
- **Identity:** application id and package `tech.mkitsolutions.supportsuite.agent` (fixed once APKs are published).
- **First scope (12.1):** ad-hoc sessions entered by hand (server and code), consent dialog, end-to-end keys per
  supporter, chat, "End session" always available, a foreground service with a permanent notification. Screen
  capture (MediaProjection, 12.2), input (AccessibilityService, 12.3), files and clipboard (12.4), signed APK and
  download (12.5) follow. Not announced: `recording.v0` – sessions that must be recorded refuse the app (as for other
  agents without recording).
- **Foreground service type:** `dataSync` until screen capture arrives; then `mediaProjection`.

## Consequences

- One Gradle build next to the .NET solution; CI gets an *Android agent* job (JVM tests, lint, debug APK).
- Crypto and protocol logic run the same tests as on the other platforms without an emulator; Android-specific code
  is kept thin.
- Later reconnect with the resume token, permanent devices and recording are additions to `core`, mirroring the C#
  agent core.
