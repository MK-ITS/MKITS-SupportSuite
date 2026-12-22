// SPDX-License-Identifier: AGPL-3.0-only
// Copyright (C) MK-ITSolutions and contributors
// @vitest-environment happy-dom

import { create } from "@bufbuild/protobuf";
import { describe, expect, it } from "vitest";
import { RemoteDisplay } from "../src/display";
import { type SessionPayload, VideoCodec, VideoFrameSchema } from "../src/gen/mkits/v0/session_pb";

/** A canvas with a 2D context that does nothing (happy-dom has none). */
function fakeCanvas(): HTMLCanvasElement {
  const canvas = document.createElement("canvas");
  Object.defineProperty(canvas, "getContext", { value: () => ({ drawImage: () => undefined }) });
  return canvas;
}

describe("frame acknowledgements", () => {
  it("acknowledges a frame that cannot be decoded, so the agent keeps sending", async () => {
    const sent: SessionPayload[] = [];
    const display = new RemoteDisplay(fakeCanvas(), (p) => sent.push(p), null);
    // A JPEG header of a plausible size but no image data: decoding fails (happy-dom has no createImageBitmap either).
    const data = new Uint8Array([0xff, 0xd8, 0xff, 0xc0, 0x00, 0x0b, 0x08, 0x00, 0x10, 0x00, 0x10, 0x01, 0x01, 0x11, 0x00]);

    display.showFrame(create(VideoFrameSchema, { codec: VideoCodec.JPEG, data, frameSequence: 7n }));
    display.showFrame(create(VideoFrameSchema, { codec: VideoCodec.H264, data, frameSequence: 8n, keyframe: true })); // not announced

    await new Promise((resolve) => setTimeout(resolve, 10));
    const acks = sent.filter((p) => p.body.case === "frameAck").map((p) => p.body.case === "frameAck" ? p.body.value.frameSequence : 0n);
    expect(acks).toEqual([7n, 8n]);
  });
});
