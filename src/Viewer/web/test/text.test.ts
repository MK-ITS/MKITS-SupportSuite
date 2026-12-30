// SPDX-License-Identifier: AGPL-3.0-only
// Copyright (C) MK-ITSolutions and contributors

import { describe, expect, it } from "vitest";
import { formatSize, formatText, typeableText } from "../src/text";

describe("formatText", () => {
  it("fills each placeholder with its value", () => {
    expect(formatText("{0} ({1})", "a.txt", "1.0 KB")).toBe("a.txt (1.0 KB)");
    expect(formatText("{1} before {0}", "a", "b")).toBe("b before a");
  });

  it("does not let a value take another placeholder's place", () => {
    // A file name from the other side must not replace the size the supporter decides on.
    expect(formatText("{0} ({1})", "invoice {1}.exe", "12.0 KB")).toBe("invoice {1}.exe (12.0 KB)");
  });

  it("inserts dollar patterns literally", () => {
    expect(formatText("Offered: {0}", "$& $` $' $$.txt")).toBe("Offered: $& $` $' $$.txt");
  });

  it("leaves placeholders without a value and repeats a value for a repeated placeholder", () => {
    expect(formatText("{0} {1} {0}", "x")).toBe("x {1} x");
  });
});

describe("formatSize", () => {
  it("picks KB, MB or GB", () => {
    expect(formatSize(1536)).toBe("1.5 KB");
    expect(formatSize(5 * 1024 * 1024)).toBe("5.0 MB");
    expect(formatSize(2 * 1024 * 1024 * 1024)).toBe("2.0 GB");
  });
});

describe("typeableText", () => {
  it("drops the trailing line break and unifies line ends", () => {
    expect(typeableText("Secret123\r\n")).toBe("Secret123");
    expect(typeableText("line 1\r\nline 2\rline 3\n\n")).toBe("line 1\nline 2\nline 3");
    expect(typeableText("\n")).toBe("");
    expect(typeableText("  spaces stay  ")).toBe("  spaces stay  ");
  });
});
