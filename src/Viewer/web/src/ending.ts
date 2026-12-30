// SPDX-License-Identifier: AGPL-3.0-only
// Copyright (C) MK-ITSolutions and contributors

/** Minutes before the end at which the supporter is warned. */
export const WARN_MINUTES: readonly number[] = [15, 5, 1];

/**
 * When to warn that the server will end the session for its maximum duration, given the time left when the page was
 * rendered: at 15, 5 and 1 minutes before – and at once if the page opens later than 15 minutes before the end. The
 * session used to end in the middle of the work without a word.
 */
export function endWarnings(endsInMs: number): { atMs: number; minutes: number }[] {
  if (!Number.isFinite(endsInMs) || endsInMs <= 0) {
    return [];
  }
  const warnings: { atMs: number; minutes: number }[] = [];
  const nowMinutes = Math.ceil(endsInMs / 60_000);
  if (nowMinutes <= WARN_MINUTES[0]! && !WARN_MINUTES.includes(nowMinutes)) {
    warnings.push({ atMs: 0, minutes: nowMinutes });
  }
  for (const minutes of WARN_MINUTES) {
    const atMs = endsInMs - minutes * 60_000;
    if (atMs >= 0) {
      warnings.push({ atMs, minutes });
    } else if (minutes === nowMinutes) {
      warnings.push({ atMs: 0, minutes });
    }
  }
  return warnings;
}
