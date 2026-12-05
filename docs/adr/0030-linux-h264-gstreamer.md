# ADR-0030: Linux H.264 through the system's GStreamer

- **Status:** Accepted
- **Date:** 2026-12-05

## Context

ADR-0027 introduced H.264 streams with a JPEG fallback and left the Linux encoder open ("royalty-free or
OS-provided"). JPEG at 15–30 frames/s costs several Mbit/s for a full-HD desktop; H.264 needs a fraction of it. The
agent is AGPL and ships as AppImage and `.deb`; bundling an H.264 encoder would make us distribute a patent-encumbered
codec, and encoder libraries have unstable C ABIs (x264's parameter struct changes with every build, libavcodec's
structs between major versions).

## Options considered

1. **Bundle x264 or OpenH264** – predictable, but we would distribute an H.264 encoder (patent licensing; Cisco's
   OpenH264 licence covers only Cisco's own binaries, downloaded at run time) and maintain struct layouts per version.
2. **libavcodec (FFmpeg) of the system** – widespread, but its API is struct-heavy and changes between major versions;
   distributions build it with different encoders.
3. **GStreamer of the system** – installed on practically every Linux desktop (the PipeWire/portal path uses it
   too), a stable 1.x C ABI that is driven by strings and plain pointers, and the encoder is a plug-in the
   distribution or the user installs (`x264enc` in plugins-ugly, `openh264enc` in plugins-bad; hardware encoders
   later). Nothing H.264-specific is shipped by us.
4. **Hardware only (VA-API)** – efficient, but many machines (VMs, servers) have none, and some distributions build
   Mesa without H.264 encoding.

## Decision

Option 3. The Linux sources (X11 and Wayland) encode H.264 with a GStreamer pipeline
`appsrc → videoconvert → <encoder> → appsink` (Annex B, one access unit per frame, no B-frames), one per viewer as in
ADR-0027, a keyframe forced by starting a new pipeline. The agent calls only exported GStreamer functions with
pointer arguments (no struct layouts) and builds the pipeline from fixed strings and numbers. It picks the first of
`x264enc` (zero latency, ultrafast) and `openh264enc` (screen content) that encodes a test frame when it is first
asked; without GStreamer or an encoder it offers only JPEG, as before. The `.deb` recommends GStreamer with
`x264enc`; the AppImage uses whatever the system has.

## Consequences

- No new bundled code or licences; H.264 availability depends on the customer's system and is visible only in the
  codec the viewer gets (JPEG otherwise).
- Encoding is in software for now (about one core at full HD and 30 frames/s with x264 ultrafast). Hardware encoders
  (`vah264enc`, `v4l2h264enc` on ARM boards) can be added as further candidates once they can be tested on real
  machines; B-frame settings have to be checked for each.
- The frame is copied once into a GStreamer buffer; XShm/XDamage capture (11.6) reduces the capture cost separately.
