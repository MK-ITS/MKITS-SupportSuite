// SPDX-License-Identifier: AGPL-3.0-only
// Copyright (C) MK-ITSolutions and contributors

/** Lines kept in the chat log; older ones are removed (as in the desktop viewer and the agents). */
export const MAX_CHAT_LINES = 500;
/** Longest message text shown, as the agent truncates its own messages. */
export const MAX_CHAT_TEXT = 4000;
/** Longest author name shown. */
export const MAX_CHAT_AUTHOR = 100;

/** Cuts `text` to at most `max` UTF-16 units without splitting a surrogate pair. */
export function clip(text: string, max: number): string {
  if (text.length <= max) {
    return text;
  }
  const end = /[\uD800-\uDBFF]/.test(text.charAt(max - 1)) ? max - 1 : max;
  return text.slice(0, end);
}

/**
 * Appends an entry to the chat log and removes the oldest beyond {@link MAX_CHAT_LINES}: a peer sending messages for
 * hours (or on purpose, as fast as the relay allows) must not grow the page without bound.
 */
export function appendBounded(log: HTMLElement, item: HTMLElement, max = MAX_CHAT_LINES): void {
  log.append(item);
  while (log.childElementCount > max) {
    log.firstElementChild!.remove();
  }
}
