// SPDX-License-Identifier: AGPL-3.0-only
// Copyright (C) MK-ITSolutions and contributors

/** How long a button waits for the confirming second click before it goes back to its normal text. */
export const CONFIRM_WINDOW_MS = 5000;

/**
 * Makes a button with consequences that cannot be undone ask for a second click: the first one shows `confirmText`,
 * a second one within {@link CONFIRM_WINDOW_MS} runs `action`. Ending a session by mistake ends it for the customer
 * too, and an ad-hoc code cannot be used again. No modal dialog – the page and the remote screen stay usable.
 */
export function confirmTwice(button: HTMLButtonElement, confirmText: string | (() => string), action: () => void, windowMs = CONFIRM_WINDOW_MS): void {
  const normalText = button.textContent ?? "";
  let timer: ReturnType<typeof setTimeout> | null = null;
  const disarm = () => {
    if (timer !== null) {
      clearTimeout(timer);
      timer = null;
    }
    button.textContent = normalText;
    delete button.dataset.confirming;
  };
  button.addEventListener("click", () => {
    if (timer === null) {
      button.textContent = typeof confirmText === "string" ? confirmText : confirmText();
      button.dataset.confirming = "true";
      timer = setTimeout(disarm, windowMs);
      return;
    }
    disarm();
    action();
  });
}
