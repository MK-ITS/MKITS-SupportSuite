// SPDX-License-Identifier: AGPL-3.0-only
// Copyright (C) MK-ITSolutions and contributors

import { describe, expect, it } from "vitest";
import { ACK_WINDOW, CHUNK_SIZE, SMALL_CHUNK_SIZE, chunkSize, uploadWindow } from "../src/files";
import { MEASURE_INTERVAL_MS, type AdaptiveWindow } from "../src/window";

const WARM_UP_MS = 5000;

/** Sends chunks for two minutes over a link with one queue (the same scenarios as AdaptiveWindowTests in C#). */
function transfer(bytesPerSecond: number, roundTripMs: number, othersWaitMs = 0): { longestWaitMs: number; used: number } {
  const end = 120_000;
  let now = 0;
  const window = uploadWindow(() => now);
  const acks: { at: number; total: number; size: number }[] = [];
  let linkFreeAt = 0;
  let sent = 0;
  let longestWaitMs = 0;
  let delivered = 0;
  for (; now < end; now += 1) {
    while (acks[0] !== undefined && acks[0].at <= now) {
      const ack = acks.shift()!;
      window.acknowledge(ack.total);
      delivered += now >= WARM_UP_MS ? ack.size : 0;
    }
    for (let size = chunkSize(window, CHUNK_SIZE); window.canSend(size); size = chunkSize(window, CHUNK_SIZE)) {
      sent += size;
      window.sending(size);
      linkFreeAt = Math.max(linkFreeAt, now) + (size / bytesPerSecond) * 1000;
      // From the middle on somebody else keeps the link's queue filled.
      acks.push({ at: linkFreeAt + roundTripMs + (now > end / 3 ? othersWaitMs : 0), total: sent, size });
    }
    if (now >= WARM_UP_MS) {
      longestWaitMs = Math.max(longestWaitMs, linkFreeAt - now); // what a mouse click sent now would wait
    }
  }
  return { longestWaitMs, used: delivered / ((bytesPerSecond * (end - WARM_UP_MS)) / 1000) };
}

describe("AdaptiveWindow", () => {
  it.each([
    [125_000, 40, 500], // 1 Mbit/s
    [250_000, 150, 500],
    [1_250_000, 30, 400],
    [12_500_000, 20, 300],
    [12_500_000, 150, 300],
  ])("keeps a link of %i bytes/s with a round trip of %i ms busy, and nobody waits longer than %i ms", (rate, roundTrip, limit) => {
    const { longestWaitMs, used } = transfer(rate, roundTrip);
    expect(longestWaitMs).toBeLessThan(limit);
    expect(used).toBeGreaterThan(0.85);
  });

  it("measures the link again when it has become slower for good", () => {
    expect(transfer(1_250_000, 30, 600).used).toBeGreaterThan(0.6); // with the old measurement: next to nothing per round trip
  });

  it("stays between its limits", () => {
    let now = 0;
    const window = uploadWindow(() => now);
    const room = (): number => {
      let bytes = 0;
      while (window.canSend(bytes + 1024)) {
        bytes += 1024;
      }
      return bytes;
    };
    expect(room()).toBe(4 * SMALL_CHUNK_SIZE);
    let sent = 0;
    const send = (tookMs: number): void => {
      const bytes = room();
      sent += bytes;
      window.sending(bytes);
      now += tookMs;
      window.acknowledge(sent);
    };
    for (let i = 0; i < 50; i += 1) {
      send(1);
    }
    expect(room()).toBe(ACK_WINDOW);
    for (let i = 0; i < 2; i += 1) {
      send(10_000);
    }
    expect(room()).toBe(2 * SMALL_CHUNK_SIZE);
    window.acknowledge(1); // older than what is known: ignored
    expect(room()).toBe(2 * SMALL_CHUNK_SIZE);
  });

  it("does not open when more is acknowledged than was sent", () => {
    const window = uploadWindow(() => 0);
    window.sending(SMALL_CHUNK_SIZE);
    window.acknowledge(Number.MAX_SAFE_INTEGER);
    expect(window.canSend(window.size)).toBe(true);
    expect(window.canSend(window.size + 1)).toBe(false);
  });

  it("closes for a measurement only until the link answered", () => {
    let now = 0;
    const window: AdaptiveWindow = uploadWindow(() => now);
    window.sending(CHUNK_SIZE);
    now += 20;
    window.acknowledge(CHUNK_SIZE);
    expect(window.canSend(CHUNK_SIZE)).toBe(true);

    now += MEASURE_INTERVAL_MS + 1;
    expect(window.canSend(2 * SMALL_CHUNK_SIZE)).toBe(true);
    expect(window.canSend(2 * SMALL_CHUNK_SIZE + 1)).toBe(false);
    window.sending(2 * SMALL_CHUNK_SIZE);
    now += 400;
    window.acknowledge(CHUNK_SIZE + 2 * SMALL_CHUNK_SIZE);
    expect(window.canSend(CHUNK_SIZE)).toBe(true);
  });
});
