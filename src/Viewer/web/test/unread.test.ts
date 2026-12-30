// SPDX-License-Identifier: AGPL-3.0-only
// Copyright (C) MK-ITSolutions and contributors

import { describe, expect, it } from "vitest";
import { type TitleDocument, UnreadTitle } from "../src/unread";

class FakeDocument implements TitleDocument {
  title = "MKITS Viewer";
  hidden = false;
  private listener: (() => void) | null = null;
  addEventListener(_type: "visibilitychange", listener: () => void): void {
    this.listener = listener;
  }
  show(hidden: boolean): void {
    this.hidden = hidden;
    this.listener?.();
  }
}

describe("UnreadTitle", () => {
  it("counts messages only while the tab is hidden and resets when it is shown", () => {
    const doc = new FakeDocument();
    const unread = new UnreadTitle(doc);

    unread.note();
    expect(doc.title).toBe("MKITS Viewer");

    doc.show(true);
    unread.note();
    unread.note();
    expect(doc.title).toBe("(2) MKITS Viewer");

    doc.show(false);
    expect(doc.title).toBe("MKITS Viewer");
    doc.show(true);
    unread.note();
    expect(doc.title).toBe("(1) MKITS Viewer");
  });
});
