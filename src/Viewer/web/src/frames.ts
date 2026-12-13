// SPDX-License-Identifier: AGPL-3.0-only
// Copyright (C) MK-ITSolutions and contributors

import type { VideoFrame } from "./gen/mkits/v0/session_pb";

/** Image bytes per part – mirrors Common/Protocol/VideoFrameParts.cs. */
export const MAX_PART_SIZE = 768 * 1024;
/** Most parts per frame (24 MiB). */
export const MAX_PARTS = 32;

/**
 * Joins video frames that the agent sent in parts because they do not fit into one relay message (docs/protocol.md §5).
 * Parts must arrive complete and in order; a frame with a missing part is dropped – the next frame shows a gap in
 * `frameSequence`, which makes the viewer ask for a keyframe. Input from the network is checked (part count and size).
 */
export class VideoFrameAssembler {
  private first: VideoFrame | null = null;
  private parts: Uint8Array[] = [];

  /** The whole frame once complete (a frame that was not split is returned as it is), otherwise `null`. */
  add(frame: VideoFrame): VideoFrame | null {
    if (frame.partCount <= 1) {
      this.clear();
      return frame;
    }
    if (frame.partCount > MAX_PARTS || frame.part >= frame.partCount || frame.data.length > MAX_PART_SIZE) {
      this.clear();
      return null;
    }
    if (frame.part === 0) {
      this.clear();
      this.first = frame;
    } else if (!this.first || frame.frameSequence !== this.first.frameSequence || frame.partCount !== this.first.partCount || frame.part !== this.parts.length) {
      this.clear(); // a part went missing (dropped by the relay) or arrived out of order
      return null;
    }

    this.parts.push(frame.data);
    if (this.parts.length < this.first.partCount) {
      return null;
    }

    const data = new Uint8Array(this.parts.reduce((sum, part) => sum + part.length, 0));
    let offset = 0;
    for (const part of this.parts) {
      data.set(part, offset);
      offset += part.length;
    }
    const whole: VideoFrame = { ...this.first, data, part: 0, partCount: 0 };
    this.clear();
    return whole;
  }

  /** Forgets a partly received frame. */
  clear(): void {
    this.first = null;
    this.parts = [];
  }
}
