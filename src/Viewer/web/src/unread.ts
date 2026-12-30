// SPDX-License-Identifier: AGPL-3.0-only
// Copyright (C) MK-ITSolutions and contributors

/** The parts of `document` the counter uses (replaceable in tests). */
export interface TitleDocument {
  title: string;
  readonly hidden: boolean;
  addEventListener(type: "visibilitychange", listener: () => void): void;
}

/**
 * Counts what the customer sent while the viewer's tab was in the background – chat messages and offered files – in
 * the tab title ("(2) MKITS Viewer"), so a supporter working in another tab sees that the customer wrote. The count
 * goes away when the tab is shown again.
 */
export class UnreadTitle {
  private readonly baseTitle: string;
  private unread = 0;

  constructor(private readonly doc: TitleDocument = document) {
    this.baseTitle = doc.title;
    doc.addEventListener("visibilitychange", () => {
      if (!doc.hidden) {
        this.unread = 0;
        doc.title = this.baseTitle;
      }
    });
  }

  /** Something arrived from the customer; counted only while the tab is hidden. */
  note(): void {
    if (!this.doc.hidden) {
      return;
    }
    this.unread++;
    this.doc.title = `(${this.unread}) ${this.baseTitle}`;
  }
}
