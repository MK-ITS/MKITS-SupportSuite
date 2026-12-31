# MKITS.SupportSuite.Agent.Linux

Linux agent (Debian 12+, Ubuntu 22.04+; x64 and arm64). ADR-0011: X11 and Wayland.

| Folder / type | Purpose |
|---|---|
| `Native/X11Native`, `XShmNative`, `TurboJpegNative`, `GStreamerNative`, `LibcNative` | P/Invoke: Xlib, XTest, XRandR, MIT-SHM (libXext, System V shm), libjpeg-turbo, GStreamer, glibc PTY/spawn |
| `Platform/X11Display` | one X connection, serialized access, quiet X error handler (Xlib would otherwise exit the process) |
| `Platform/X11ScreenSource`, `X11ShmImage` | monitors from XRandR, capture per monitor into a MIT-SHM segment (0600, removed right after attaching) or with `XGetImage` where the X server does not accept it (remote, another user's server), JPEG via libjpeg-turbo |
| `Platform/H264Streams`, `GStreamerH264Encoder` | H.264 per viewer through the system's GStreamer (ADR-0030; `x264enc` or `openh264enc`), used by the X11 and Wayland sources; JPEG without it |
| `Platform/X11InputInjector`, `X11TextTyper`, `KeyCodes` | XTest: pointer, buttons, wheel, keys by physical position (evdev code + 8), text with the layout's own keys, other characters on keys that have none (`X11TextTyper`) |
| `Platform/PtyShellHost` | shells on a pseudo terminal (`posix_openpt`, `posix_spawn`, `setsid --ctty`) |
| `Wayland/` | Wayland (ADR-0026): `PortalSession` (xdg-desktop-portal RemoteDesktop + ScreenCast over D-Bus), `PipeWireCapture` (libpipewire, hand-built SPA format POD), `WaylandScreenSource`, `PortalInputInjector` |
| `Gui/` | graphical ad-hoc client (Avalonia, code-only UI): session window, consent and file dialogs, connect window |
| `Terminal/` | terminal ad-hoc client (`--terminal`, or automatically without a graphical desktop) |
| `Permanent/` | installed agent (ADR-0025): `--install`/`--uninstall`, systemd service (`AgentService`), X display of the logged-on user (`DesktopLocator`, `XAuthority`, `SessionDesktop`), session window in the user's session (`UserSessionConnector`, `UserProcess`), root shell |
| `../../../deploy/linux/build-appimage.sh` | AppImage (self-contained folder + bundled libjpeg-turbo); also built into the server image |
| `../../../deploy/linux/build-deb.sh`, `mkits-agent.service`, `deb/` | `.deb` package of the installed agent with the systemd unit |
| `../../../deploy/linux/arch.sh`, `install-arm64-turbojpeg.sh` | `TARGET_ARCH=arm64` for both build scripts (native on ARM, or cross on x86_64 with the arm64 libjpeg-turbo via multiarch) |

Runtime dependencies (Debian / Ubuntu package names): `libx11-6`, `libxtst6`, `libxrandr2`, `libxext6` (shared-memory capture; optional), `libturbojpeg0` / `libturbojpeg`, `util-linux` (`setsid`, `runuser`); for H.264 video `gstreamer1.0-plugins-base` and `gstreamer1.0-plugins-ugly` (or `gstreamer1.0-plugins-bad` with OpenH264) – without them the agent sends JPEG.

Installed agent: `sudo apt install ./mkits-agent_<version>_amd64.deb`, then `sudo mkits-agent --install --server https://support.example.com --token <enrollment token>` (`--reenroll` for a new identity, `--uninstall` to disconnect). Log: `journalctl -u mkits-agent` (more detail with `"LogLevel": "Debug"` in `/etc/mkits-agent/agent.json`). Configuration in `/etc/mkits-agent`, identity in `/var/lib/mkits-agent` (root only). The remote shell of the installed agent runs as root.

Try it on an X11 desktop: `mkits-agent --server https://support.example.com --code 12345678` (add `--terminal` for the terminal version). Customers get `MKITS-Support_<host>_<code>.AppImage` from the portal; on systems without FUSE run it with `--appimage-extract-and-run`. On Wayland desktops (GNOME, KDE) the client uses the desktop portal: the desktop asks which screens to share and whether remote control is allowed (needs `xdg-desktop-portal` with the desktop's backend and PipeWire). The installed agent uses the same portal from its session window (ADR-0026).

Tests: `tests/MKITS.SupportSuite.Agent.Linux.Tests` start their own Xvfb (`sudo apt install xvfb libxtst6 libxrandr2 libturbojpeg`; H.264 tests: `gstreamer1.0-plugins-base gstreamer1.0-plugins-ugly`).
