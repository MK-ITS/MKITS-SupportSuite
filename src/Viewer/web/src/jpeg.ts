// SPDX-License-Identifier: AGPL-3.0-only
// Copyright (C) MK-ITSolutions and contributors

/** Longest side accepted. */
export const MAX_SIDE = 16384;
/**
 * Most pixels accepted: 64 megapixels (256 MiB decoded), about twice an 8K monitor, enough for a Wayland desktop that
 * shares the whole workspace as one stream.
 */
export const MAX_PIXELS = 64 * 1024 * 1024;

/**
 * The image size from a JPEG header, without decoding; `null` if the header is broken or has no frame header. A frame of
 * a few hundred bytes can declare 65535 × 65535 pixels – 16 GiB once decoded – so the viewer checks the size first. The
 * same rules as `JpegHeader` (Common) in the desktop viewer and the agents.
 */
export function jpegSize(data: Uint8Array): { width: number; height: number } | null {
  if (data.length < 4 || data[0] !== 0xff || data[1] !== 0xd8) {
    return null;
  }
  const u16 = (at: number) => (data[at]! << 8) | data[at + 1]!;
  let position = 2;
  while (position + 4 <= data.length) {
    if (data[position] !== 0xff) {
      return null;
    }
    const marker = data[position + 1]!;
    if (marker === 0xff) {
      position++; // fill byte
      continue;
    }
    if (marker === 0x01 || (marker >= 0xd0 && marker <= 0xd7)) {
      position += 2; // no length
      continue;
    }
    if (marker === 0xd9 || marker === 0xda) {
      return null; // end of image or start of scan before any frame header
    }
    const length = u16(position + 2);
    if (length < 2) {
      return null;
    }
    // SOF0–SOF15 except DHT (C4), JPG (C8) and DAC (CC).
    if (marker >= 0xc0 && marker <= 0xcf && marker !== 0xc4 && marker !== 0xc8 && marker !== 0xcc) {
      if (length < 7 || position + 9 > data.length) {
        return null;
      }
      const height = u16(position + 5);
      const width = u16(position + 7);
      return width > 0 && height > 0 ? { width, height } : null;
    }
    position += 2 + length;
  }
  return null;
}

/** Whether a JPEG frame has a readable header and a size within {@link MAX_SIDE} and {@link MAX_PIXELS}. */
export function acceptableJpeg(data: Uint8Array): boolean {
  const size = jpegSize(data);
  return size !== null && size.width <= MAX_SIDE && size.height <= MAX_SIDE && size.width * size.height <= MAX_PIXELS;
}
