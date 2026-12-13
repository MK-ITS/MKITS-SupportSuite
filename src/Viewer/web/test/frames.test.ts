// SPDX-License-Identifier: AGPL-3.0-only
// Copyright (C) MK-ITSolutions and contributors

import { create } from "@bufbuild/protobuf";
import { describe, expect, it } from "vitest";
import { MAX_PART_SIZE, MAX_PARTS, VideoFrameAssembler } from "../src/frames";
import { type VideoFrame, VideoFrameSchema } from "../src/gen/mkits/v0/session_pb";

/** Splits like the agent does (Common/Protocol/VideoFrameParts.cs). */
function split(sequence: bigint, size: number): { whole: VideoFrame; parts: VideoFrame[] } {
  const data = new Uint8Array(size).map((_, i) => i % 251);
  const whole = create(VideoFrameSchema, { monitorId: 1, width: 3840, height: 2160, frameSequence: sequence, data });
  const count = Math.ceil(size / MAX_PART_SIZE);
  const parts = Array.from({ length: count }, (_, i) =>
    create(VideoFrameSchema, { ...whole, data: data.subarray(i * MAX_PART_SIZE, Math.min(size, (i + 1) * MAX_PART_SIZE)), part: i, partCount: count }));
  return { whole, parts };
}

describe("VideoFrameAssembler", () => {
  it("passes a frame that was not split", () => {
    const frame = create(VideoFrameSchema, { frameSequence: 1n, data: new Uint8Array(10) });
    expect(new VideoFrameAssembler().add(frame)).toBe(frame);
  });

  it("joins the parts of a large frame", () => {
    const { whole, parts } = split(5n, 2 * MAX_PART_SIZE + 7);
    const assembler = new VideoFrameAssembler();

    expect(assembler.add(parts[0]!)).toBeNull();
    expect(assembler.add(parts[1]!)).toBeNull();
    const joined = assembler.add(parts[2]!);

    expect(joined?.frameSequence).toBe(5n);
    expect(joined?.partCount).toBe(0);
    expect(joined?.width).toBe(3840);
    expect(joined?.data).toEqual(whole.data);
  });

  it("drops a frame with a missing part and takes the next one", () => {
    const first = split(1n, 2 * MAX_PART_SIZE).parts;
    const second = split(2n, 2 * MAX_PART_SIZE).parts;
    const assembler = new VideoFrameAssembler();

    expect(assembler.add(first[0]!)).toBeNull();
    expect(assembler.add(second[1]!)).toBeNull(); // the relay dropped the rest of the first frame
    expect(assembler.add(first[1]!)).toBeNull();
    expect(assembler.add(second[0]!)).toBeNull();
    expect(assembler.add(second[1]!)?.frameSequence).toBe(2n);
  });

  it("drops hostile parts", () => {
    const assembler = new VideoFrameAssembler();
    expect(assembler.add(create(VideoFrameSchema, { part: 0, partCount: MAX_PARTS + 1, data: new Uint8Array(1) }))).toBeNull();
    expect(assembler.add(create(VideoFrameSchema, { part: 2, partCount: 2, data: new Uint8Array(1) }))).toBeNull();
    expect(assembler.add(create(VideoFrameSchema, { part: 0, partCount: 2, data: new Uint8Array(MAX_PART_SIZE + 1) }))).toBeNull();
  });
});
