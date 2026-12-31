// SPDX-License-Identifier: AGPL-3.0-only
// Copyright (C) MK-ITSolutions and contributors

import { describe, expect, it } from "vitest";
import { BACKGROUND_FPS, buttonMask, contentBox, effectiveQuality, HeldInput, modifierBits, normalize, qualityFor, shownMonitor } from "../src/display";

describe("display helpers", () => {
  it("normalizes canvas coordinates to 0..65535 and clamps", () => {
    expect(normalize(0, 0, 800, 600)).toEqual({ x: 0, y: 0 });
    expect(normalize(800, 600, 800, 600)).toEqual({ x: 65535, y: 65535 });
    expect(normalize(400, 300, 800, 600)).toEqual({ x: 32768, y: 32768 });
    expect(normalize(-5, 9999, 800, 600)).toEqual({ x: 0, y: 65535 });
  });

  it("computes the letterboxed image area", () => {
    expect(contentBox(1000, 500, 1920, 1080)).toEqual({ left: (1000 - 888.888_888_888_888_9) / 2, top: 0, width: 888.888_888_888_888_9, height: 500 });
    expect(contentBox(800, 800, 1600, 800)).toEqual({ left: 0, top: 200, width: 800, height: 400 });
    expect(contentBox(800, 600, 0, 0)).toEqual({ left: 0, top: 0, width: 800, height: 600 });
  });

  it("maps modifiers and buttons", () => {
    expect(modifierBits({ shiftKey: true, ctrlKey: true, altKey: false, metaKey: true })).toBe(11);
    expect(buttonMask(1 | 2 | 64)).toBe(3);
  });

  it("keeps the shown monitor while it exists, otherwise falls back to the primary", () => {
    const both = [{ id: 1, primary: true }, { id: 2, primary: false }];
    expect(shownMonitor(both, 0)).toBe(1); // joining
    expect(shownMonitor(both, 2)).toBe(2); // still there
    expect(shownMonitor([{ id: 1, primary: true }], 2)).toBe(1); // unplugged
    expect(shownMonitor([{ id: 3, primary: false }], 2)).toBe(3); // no primary reported
    expect(shownMonitor([], 2)).toBe(2); // screen not available (locked): it goes on with this one afterwards
  });

  it("maps quality presets and falls back to balanced", () => {
    expect(qualityFor("speed")).toEqual({ maxFps: 10, preferQuality: false });
    expect(qualityFor("balanced")).toEqual({ maxFps: 15, preferQuality: false });
    expect(qualityFor("best")).toEqual({ maxFps: 30, preferQuality: true });
    expect(qualityFor("<script>")).toEqual(qualityFor("balanced"));
  });

  it("asks for a frame a second while the tab is in the background, keeping the rest", () => {
    expect(effectiveQuality(qualityFor("best"), true)).toEqual({ maxFps: BACKGROUND_FPS, preferQuality: true });
    expect(effectiveQuality(qualityFor("best"), false)).toEqual(qualityFor("best"));
  });
});

describe("HeldInput", () => {
  it("returns the keys and the button still pressed, then forgets them", () => {
    const held = new HeldInput();
    held.key("AltLeft", true);
    held.key("KeyA", true);
    held.key("KeyA", false);
    held.mouse(100, 200, 1);

    expect(held.release(true)).toEqual({ keys: ["AltLeft"], releaseAt: { x: 100, y: 200 } });
    expect(held.release(true)).toEqual({ keys: [], releaseAt: null });
  });

  it("keeps the keys when only the pointer was lost (Shift+click)", () => {
    const held = new HeldInput();
    held.key("ShiftLeft", true);
    held.mouse(5, 6, 1);

    expect(held.release(false)).toEqual({ keys: [], releaseAt: { x: 5, y: 6 } });
    expect(held.release(true)).toEqual({ keys: ["ShiftLeft"], releaseAt: null });
  });

  it("has nothing to release after a normal click", () => {
    const held = new HeldInput();
    held.mouse(1, 1, 1);
    held.mouse(1, 1, 0);

    expect(held.release(false).releaseAt).toBeNull();
  });
});
