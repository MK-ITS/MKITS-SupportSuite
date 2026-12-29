// SPDX-License-Identifier: AGPL-3.0-only
// Copyright (C) MK-ITSolutions and contributors

/** A mouse wheel notch in the browser's units: Chrome and Edge report 100 px per notch, Firefox 3 lines. */
export const PIXELS_PER_NOTCH = 100;
export const LINES_PER_NOTCH = 3;
/** A pause longer than this starts a new gesture, whose first event always scrolls (see {@link WheelAccumulator}). */
export const GESTURE_GAP_MS = 250;
/** Deltas from this many notches on come from a wheel with clicks and are sent as they are. */
const NOTCH_LIKE = 0.5;
const MAX_NOTCHES = 100;

/** A `WheelEvent` delta in notches (1 = one click of an ordinary mouse wheel), whatever its `deltaMode`. */
export function wheelUnits(delta: number, deltaMode: number): number {
  switch (deltaMode) {
    case 1: // DOM_DELTA_LINE
      return delta / LINES_PER_NOTCH;
    case 2: // DOM_DELTA_PAGE
      return delta;
    default: // DOM_DELTA_PIXEL
      return delta / PIXELS_PER_NOTCH;
  }
}

/**
 * Turns wheel deltas into whole notches for the protocol (`wheel_x`/`wheel_y`; the sign is kept). A wheel with clicks
 * sends a notch per event. A touchpad sends a stream of tiny deltas, and counting each as a notch scrolled the remote
 * screen many times faster than the gesture: those are summed up and sent as a notch per notch's worth of movement.
 * The first event of a gesture (after a pause or a change of direction) always scrolls one notch, so a small flick
 * or a slowly turned high-resolution wheel is not swallowed.
 */
export class WheelAccumulator {
  private sum = 0;
  private direction = 0;
  private last = Number.NEGATIVE_INFINITY;

  take(units: number, now: number): number {
    if (units === 0 || Number.isNaN(units)) {
      return 0;
    }
    if (Math.abs(units) >= NOTCH_LIKE) {
      this.direction = 0; // a click of a wheel ends any touchpad gesture
      this.sum = 0;
      return Math.sign(units) * Math.max(1, Math.round(Math.min(Math.abs(units), MAX_NOTCHES)));
    }
    const direction = Math.sign(units);
    const fresh = direction !== this.direction || now - this.last > GESTURE_GAP_MS;
    this.direction = direction;
    this.last = now;
    if (fresh) {
      this.sum = 0;
      return direction;
    }
    this.sum += units;
    const notches = Math.trunc(this.sum);
    this.sum -= notches;
    return notches;
  }
}
