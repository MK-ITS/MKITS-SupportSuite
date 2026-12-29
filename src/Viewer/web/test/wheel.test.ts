// SPDX-License-Identifier: AGPL-3.0-only
// Copyright (C) MK-ITSolutions and contributors

import { describe, expect, it } from "vitest";
import { GESTURE_GAP_MS, WheelAccumulator, wheelUnits } from "../src/wheel";

describe("wheelUnits", () => {
  it("converts pixels, lines and pages to notches", () => {
    expect(wheelUnits(100, 0)).toBe(1);
    expect(wheelUnits(-3, 1)).toBe(-1);
    expect(wheelUnits(2, 2)).toBe(2);
  });
});

describe("WheelAccumulator", () => {
  it("sends a notch per click of an ordinary wheel", () => {
    const wheel = new WheelAccumulator();
    expect(wheel.take(1, 0)).toBe(1);
    expect(wheel.take(1, 10)).toBe(1);
    expect(wheel.take(-2, 20)).toBe(-2);
    expect(wheel.take(1.25, 30)).toBe(1);
    expect(wheel.take(1e9, 40)).toBe(100);
    expect(wheel.take(Number.NaN, 50)).toBe(0);
  });

  it("scrolls a touchpad stream by its distance, not by its number of events", () => {
    const wheel = new WheelAccumulator();
    // 60 events of 4 px in one second: 240 px, i.e. 2.4 notches – each counted as a notch it was 60.
    let notches = 0;
    for (let i = 0; i < 60; i++) {
      notches += wheel.take(0.04, i * 16);
    }
    expect(notches).toBeGreaterThanOrEqual(2);
    expect(notches).toBeLessThanOrEqual(4);
  });

  it("always scrolls on the first event of a gesture", () => {
    const wheel = new WheelAccumulator();
    expect(wheel.take(0.04, 0)).toBe(1);
    expect(wheel.take(0.04, 16)).toBe(0);
    expect(wheel.take(0.04, 16 + GESTURE_GAP_MS + 1)).toBe(1); // after a pause
    expect(wheel.take(-0.04, 16 + GESTURE_GAP_MS + 10)).toBe(-1); // the other way round
  });
});
