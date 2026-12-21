// SPDX-License-Identifier: AGPL-3.0-only
// Copyright (C) MK-ITSolutions and contributors

import { describe, expect, it } from "vitest";
import { acceptableJpeg, jpegSize } from "../src/jpeg";

/** SOI, an APP0 segment, a fill byte, then a frame header with the given size. */
const header = (width: number, height: number, startOfFrame = 0xc0) => new Uint8Array([
  0xff, 0xd8,
  0xff, 0xe0, 0x00, 0x06, 0x4a, 0x46, 0x49, 0x46,
  0xff, 0xff, startOfFrame, 0x00, 0x0b, 0x08,
  height >> 8, height & 0xff, width >> 8, width & 0xff,
  0x01, 0x01, 0x11, 0x00,
]);

describe("jpegSize", () => {
  it("reads the frame header", () => {
    expect(jpegSize(header(1920, 1080))).toEqual({ width: 1920, height: 1080 });
    expect(jpegSize(header(7680, 4320, 0xc2))).toEqual({ width: 7680, height: 4320 }); // progressive
    expect(acceptableJpeg(header(7680, 4320))).toBe(true);
    expect(acceptableJpeg(header(16384, 4096))).toBe(true); // exactly the limits
  });

  it("refuses sizes no monitor sends", () => {
    expect(acceptableJpeg(header(65535, 65535))).toBe(false); // a decompression bomb: 16 GiB decoded
    expect(acceptableJpeg(header(16385, 100))).toBe(false);
    expect(acceptableJpeg(header(16384, 4097))).toBe(false);
    expect(acceptableJpeg(header(100, 0))).toBe(false);
  });

  it("refuses broken input", () => {
    expect(jpegSize(new Uint8Array())).toBeNull();
    expect(jpegSize(new Uint8Array([0x89, 0x50, 0x4e, 0x47]))).toBeNull();
    expect(jpegSize(header(10, 10).slice(0, 12))).toBeNull();
    expect(jpegSize(new Uint8Array([0xff, 0xd8, 0xff, 0xda, 0x00, 0x02]))).toBeNull();
    expect(jpegSize(new Uint8Array([0xff, 0xd8, 0xff, 0xe0, 0x00, 0x01]))).toBeNull();
  });
});
