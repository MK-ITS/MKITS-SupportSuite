// SPDX-License-Identifier: AGPL-3.0-only
// Copyright (C) MK-ITSolutions and contributors

import { describe, expect, it } from "vitest";
import { endWarnings } from "../src/ending";

const minute = 60_000;

describe("endWarnings", () => {
  it("warns 15, 5 and 1 minutes before the end", () => {
    expect(endWarnings(8 * 60 * minute)).toEqual([
      { atMs: 8 * 60 * minute - 15 * minute, minutes: 15 },
      { atMs: 8 * 60 * minute - 5 * minute, minutes: 5 },
      { atMs: 8 * 60 * minute - minute, minutes: 1 },
    ]);
  });

  it("warns at once when the page opens later, then at the remaining marks", () => {
    expect(endWarnings(10 * minute)).toEqual([
      { atMs: 0, minutes: 10 },
      { atMs: 5 * minute, minutes: 5 },
      { atMs: 9 * minute, minutes: 1 },
    ]);
    expect(endWarnings(4.5 * minute)).toEqual([
      { atMs: 0, minutes: 5 },
      { atMs: 3.5 * minute, minutes: 1 },
    ]);
  });

  it("has nothing to say without a known end", () => {
    expect(endWarnings(0)).toEqual([]);
    expect(endWarnings(Number.NaN)).toEqual([]);
  });
});
