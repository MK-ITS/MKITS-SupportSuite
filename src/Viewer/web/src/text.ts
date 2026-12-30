// SPDX-License-Identifier: AGPL-3.0-only
// Copyright (C) MK-ITSolutions and contributors

/**
 * Fills the `{0}`, `{1}` … placeholders of a localized text in one pass. Chained `String.replace` calls are wrong for
 * values from the other side: a file name containing `{1}` would take the place of the size shown next to it, and
 * `$&` or `` $` `` in it would be expanded as replacement patterns. Here every placeholder of the template is replaced
 * once, values are inserted literally, and placeholders without a value stay as they are.
 */
export function formatText(template: string, ...values: readonly string[]): string {
  return template.replace(/\{(\d)\}/g, (placeholder, index: string) => values[Number(index)] ?? placeholder);
}

/** A file size for people: KB below a megabyte, MB below a gigabyte, GB above (binary units, one decimal). */
export function formatSize(bytes: number): string {
  if (bytes < 1024 * 1024) {
    return `${(bytes / 1024).toFixed(1)} KB`;
  }
  if (bytes < 1024 * 1024 * 1024) {
    return `${(bytes / 1024 / 1024).toFixed(1)} MB`;
  }
  return `${(bytes / 1024 / 1024 / 1024).toFixed(1)} GB`;
}

/** Most characters typed in one go: the agents type at most 4096 (InputHandler.MaxTextLength). */
export const MAX_TYPED_TEXT = 4096;

/**
 * The clipboard text to type on the remote computer: line ends as `\n`, without the line break a copied password or
 * line often ends with – typed, it would press Enter and submit a half-filled form.
 */
export function typeableText(text: string): string {
  return text.replace(/\r\n?/g, "\n").replace(/\n+$/, "");
}
