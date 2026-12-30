// SPDX-License-Identifier: AGPL-3.0-only
// @vitest-environment happy-dom
// Copyright (C) MK-ITSolutions and contributors

import { describe, expect, it, vi } from "vitest";
import { Fullscreen, type FullscreenDocument, type KeyboardLock } from "../src/fullscreen";

class FakeDocument implements FullscreenDocument {
  fullscreenElement: Element | null = null;
  private listener: (() => void) | null = null;
  constructor(readonly fullscreenEnabled = true) {}
  exitFullscreen(): Promise<void> {
    this.set(null);
    return Promise.resolve();
  }
  addEventListener(_type: "fullscreenchange", listener: () => void): void {
    this.listener = listener;
  }
  set(element: Element | null): void {
    this.fullscreenElement = element;
    this.listener?.();
  }
}

const setup = (enabled = true) => {
  const target = document.createElement("div");
  const button = document.createElement("button");
  const doc = new FakeDocument(enabled);
  const keyboard: KeyboardLock = { lock: vi.fn(() => Promise.resolve()), unlock: vi.fn() };
  target.requestFullscreen = vi.fn(() => {
    doc.set(target);
    return Promise.resolve();
  });
  const changes: boolean[] = [];
  const fullscreen = new Fullscreen(target, button, (active) => changes.push(active), doc, keyboard);
  fullscreen.attach();
  return { target, button, doc, keyboard, fullscreen, changes };
};

describe("Fullscreen", () => {
  it("locks the keyboard in full screen and unlocks it when leaving", async () => {
    const { button, keyboard, fullscreen, changes } = setup();

    await fullscreen.toggle();
    expect(fullscreen.active).toBe(true);
    expect(button.getAttribute("aria-pressed")).toBe("true");
    expect(keyboard.lock).toHaveBeenCalledTimes(1);

    await fullscreen.toggle();
    expect(fullscreen.active).toBe(false);
    expect(button.getAttribute("aria-pressed")).toBe("false");
    expect(keyboard.unlock).toHaveBeenCalledTimes(1);
    expect(changes).toEqual([true, false]);
  });

  it("unlocks the keyboard when the browser leaves full screen on its own (Esc held)", async () => {
    const { doc, keyboard, fullscreen } = setup();
    await fullscreen.toggle();

    doc.set(null);

    expect(keyboard.unlock).toHaveBeenCalledTimes(1);
  });

  it("hides the button where full screen is not available", () => {
    const { button } = setup(false);
    expect(button.hidden).toBe(true);
  });

  it("stays as it is when the browser refuses", async () => {
    const { target, fullscreen } = setup();
    target.requestFullscreen = vi.fn(() => Promise.reject(new Error("denied")));

    await expect(fullscreen.toggle()).resolves.toBeUndefined();
    expect(fullscreen.active).toBe(false);
  });
});
