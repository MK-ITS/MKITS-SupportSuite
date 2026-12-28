// SPDX-License-Identifier: AGPL-3.0-only
// Copyright (C) MK-ITSolutions and contributors

import { describe, expect, it } from "vitest";
import { avcCodecString, type DecoderFactory, type DecoderLike, H264Stream, MAX_DECODER_FAILURES, nalUnits } from "../src/video";

// Annex B: SPS (High profile 0x64, constraints 0x00, level 4.0 = 0x28), PPS, IDR slice.
const keyframe = new Uint8Array([0, 0, 0, 1, 0x67, 0x64, 0x00, 0x28, 0xac, 0, 0, 0, 1, 0x68, 0xee, 0x3c, 0x80, 0, 0, 1, 0x65, 0x88, 0x84]);
const delta = new Uint8Array([0, 0, 0, 1, 0x41, 0x9a, 0x02]);

class FakeDecoder implements DecoderLike {
  state = "unconfigured";
  readonly calls: string[] = [];
  configure(config: { codec: string }): void {
    this.state = "configured";
    this.calls.push(`configure ${config.codec}`);
  }
  decode(chunk: unknown): void {
    this.calls.push(`decode ${(chunk as { type: string }).type}`);
  }
  reset(): void {
    this.state = "unconfigured";
    this.calls.push("reset");
  }
  close(): void {
    this.state = "closed";
  }
}

function setup() {
  const decoder = new FakeDecoder();
  let requests = 0;
  let clock = 0;
  const factory: DecoderFactory = { create: () => decoder, chunk: (init) => init };
  const stream = new H264Stream(factory, () => undefined, () => requests++, () => clock);
  return { decoder, stream, requests: () => requests, advance: (ms: number) => (clock += ms) };
}

describe("H.264 helpers", () => {
  it("finds NAL units and builds the codec string from the SPS", () => {
    expect(nalUnits(keyframe)).toEqual([4, 13, 20]);
    expect(avcCodecString(keyframe)).toBe("avc1.640028");
    expect(avcCodecString(delta)).toBeNull();
  });
});

describe("H264Stream", () => {
  it("configures on the keyframe and decodes the following deltas", () => {
    const { decoder, stream, requests } = setup();
    expect(stream.decode(keyframe, true, 0, false)).toBe(true);
    expect(stream.decode(delta, false, 1, false)).toBe(true);
    expect(decoder.calls).toEqual(["configure avc1.640028", "decode key", "decode delta"]);
    expect(requests()).toBe(0);
  });

  it("drops deltas before the first keyframe and asks for one (at most once a second)", () => {
    const { decoder, stream, requests, advance } = setup();
    expect(stream.decode(delta, false, 0, false)).toBe(false);
    expect(stream.decode(delta, false, 1, false)).toBe(false);
    advance(1500);
    expect(stream.decode(delta, false, 2, false)).toBe(false);
    expect(decoder.calls).toEqual([]);
    expect(requests()).toBe(2);
  });

  it("after a gap drops deltas until the next keyframe", () => {
    const { decoder, stream, requests } = setup();
    stream.decode(keyframe, true, 0, false);
    expect(stream.decode(delta, false, 1, true)).toBe(false); // frames were lost before this one
    expect(stream.decode(delta, false, 2, false)).toBe(false);
    expect(stream.decode(keyframe, true, 3, false)).toBe(true);
    expect(stream.decode(delta, false, 4, false)).toBe(true);
    expect(decoder.calls).toEqual(["configure avc1.640028", "decode key", "reset", "configure avc1.640028", "decode key", "decode delta"]);
    expect(requests()).toBe(1);
  });

  it("a keyframe without SPS is treated as lost", () => {
    const { stream, requests } = setup();
    expect(stream.decode(delta, true, 0, false)).toBe(false);
    expect(requests()).toBe(1);
  });

  it("gives up after repeated decoder failures without a decoded frame, so the viewer can switch to JPEG", () => {
    // A decoder that cannot do this profile/level: configure succeeds, then the error callback closes it.
    let fail: ((e: unknown) => void) | null = null;
    let output: ((frame: { close(): void }) => void) | null = null;
    const decoder = new FakeDecoder();
    const factory: DecoderFactory = {
      create: (out, error) => {
        output = out;
        fail = error;
        decoder.state = "unconfigured";
        return decoder;
      },
      chunk: (init) => init,
    };
    let unusable = 0;
    let clock = 0;
    const stream = new H264Stream(factory, () => undefined, () => undefined, () => clock, () => unusable++);

    // One failure, then a decoded frame: it works after all, the count starts again.
    stream.decode(keyframe, true, 0, false);
    fail!(new Error("decode"));
    stream.decode(keyframe, true, 1, false);
    output!({ close: () => undefined });
    for (let i = 0; i < MAX_DECODER_FAILURES - 1; i++) {
      clock += 1000;
      stream.decode(keyframe, true, 2 + i, false);
      decoder.close();
      fail!(new Error("NotSupportedError"));
    }
    expect(unusable).toBe(0);

    clock += 1000;
    stream.decode(keyframe, true, 10, false);
    decoder.close();
    fail!(new Error("NotSupportedError"));
    expect(unusable).toBe(1);

    // Once only, also when more errors follow.
    fail!(new Error("again"));
    expect(unusable).toBe(1);
  });

  it("counts a configure that throws as a failure, not as an exception for the caller", () => {
    const decoder = new FakeDecoder();
    decoder.configure = () => {
      throw new TypeError("invalid config");
    };
    let unusable = 0;
    const stream = new H264Stream({ create: () => decoder, chunk: (init) => init }, () => undefined, () => undefined, () => 0, () => unusable++);

    for (let i = 0; i < MAX_DECODER_FAILURES; i++) {
      expect(stream.decode(keyframe, true, i, false)).toBe(false);
    }
    expect(unusable).toBe(1);
  });
});
