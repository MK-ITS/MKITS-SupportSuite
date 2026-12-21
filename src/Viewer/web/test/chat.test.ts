// SPDX-License-Identifier: AGPL-3.0-only
// Copyright (C) MK-ITSolutions and contributors
// @vitest-environment happy-dom

import { describe, expect, it } from "vitest";
import { appendBounded, clip } from "../src/chat";

describe("chat log", () => {
  it("keeps only the newest entries", () => {
    const log = document.createElement("ol");
    for (let i = 0; i < 7; i++) {
      const item = document.createElement("li");
      item.textContent = String(i);
      appendBounded(log, item, 5);
    }

    expect([...log.children].map((c) => c.textContent)).toEqual(["2", "3", "4", "5", "6"]);
  });

  it("clips long text without splitting a surrogate pair", () => {
    expect(clip("abc", 5)).toBe("abc");
    expect(clip("abcdef", 3)).toBe("abc");
    expect(clip("ab\u{1F600}", 3)).toBe("ab");
  });
});
