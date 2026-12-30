// SPDX-License-Identifier: AGPL-3.0-only
// Copyright (C) MK-ITSolutions and contributors

/** The Keyboard Lock API (Chromium: Chrome, Edge, Opera); not in the DOM typings yet. */
export interface KeyboardLock {
  lock(keyCodes?: string[]): Promise<void>;
  unlock(): void;
}

/** The parts of `document` the full screen mode uses (replaceable in tests). */
export interface FullscreenDocument {
  readonly fullscreenEnabled: boolean;
  readonly fullscreenElement: Element | null;
  exitFullscreen(): Promise<void>;
  addEventListener(type: "fullscreenchange", listener: () => void): void;
}

/**
 * Full screen for the viewer (toolbar, remote screen and chat). Where the browser has the Keyboard Lock API, every key
 * is captured while in full screen: shortcuts that the browser or the operating system would otherwise take – Alt+Tab,
 * the Windows key, Ctrl+W, Ctrl+T, Esc – go to the customer's computer. Holding Esc, or the button, leaves full screen.
 */
export class Fullscreen {
  constructor(
    private readonly target: HTMLElement,
    private readonly button: HTMLButtonElement,
    private readonly changedTo: (active: boolean) => void = () => undefined,
    private readonly doc: FullscreenDocument = document,
    private readonly keyboard: KeyboardLock | undefined = (navigator as Navigator & { keyboard?: KeyboardLock }).keyboard,
  ) {}

  /** Wires the button; hides it where the browser cannot show the page in full screen (e.g. Safari on the iPhone). */
  attach(): void {
    if (!this.doc.fullscreenEnabled) {
      this.button.hidden = true;
      return;
    }
    this.button.addEventListener("click", () => void this.toggle());
    this.doc.addEventListener("fullscreenchange", () => this.changed());
  }

  get active(): boolean {
    return this.doc.fullscreenElement === this.target;
  }

  async toggle(): Promise<void> {
    try {
      if (this.active) {
        await this.doc.exitFullscreen();
      } else {
        await this.target.requestFullscreen({ navigationUI: "hide" });
      }
    } catch {
      // Refused (no user gesture, a policy): the page simply stays as it is.
    }
  }

  private changed(): void {
    const active = this.active;
    this.button.setAttribute("aria-pressed", String(active));
    if (active) {
      this.keyboard?.lock().catch(() => undefined); // without it, the browser keeps its own shortcuts
    } else {
      this.keyboard?.unlock();
    }
    this.changedTo(active);
  }
}
