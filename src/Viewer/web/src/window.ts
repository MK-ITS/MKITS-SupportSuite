// SPDX-License-Identifier: AGPL-3.0-only
// Copyright (C) MK-ITSolutions and contributors

/** How long data may wait on the way for others that were sent before it. */
export const QUEUEING_MS = 300;

/** The shortest time counts this long, then it is measured again. */
export const MEASURE_INTERVAL_MS = 30_000;

/**
 * How many bytes may be on the way without an acknowledgment – the same as AdaptiveWindow in Common (C#), which explains
 * it: an upload must not put the mouse and the keyboard seconds behind on a slow link.
 */
export class AdaptiveWindow {
  private readonly onTheWay: { total: number; ahead: number; sentAt: number }[] = [];
  private sent = 0;
  private acknowledged = 0;
  private shortest: number | null = null;
  private shortestAt = 0;
  private wasFull = false;

  constructor(private readonly minimum: number, private current: number, private readonly maximum: number, private readonly now: () => number = () => performance.now()) {}

  /** Most bytes that may be on the way now. */
  get size(): number {
    return this.mustMeasure() ? this.minimum : this.current;
  }

  /** Whether `bytes` more may be sent now. */
  canSend(bytes: number): boolean {
    return this.sent + bytes - this.acknowledged <= this.size;
  }

  /** Right before `bytes` are sent. */
  sending(bytes: number): void {
    this.sent += bytes;
    this.onTheWay.push({ total: this.sent, ahead: this.sent - this.acknowledged, sentAt: this.now() });
  }

  /** The receiver has `claimed` bytes since the start. */
  acknowledge(claimed: number): void {
    const total = Math.min(claimed, this.sent); // more than was sent would open the window for good
    if (total <= this.acknowledged) {
      return;
    }
    const gained = total - this.acknowledged;
    this.acknowledged = total;
    let last: { ahead: number; sentAt: number } | undefined;
    while (this.onTheWay[0] !== undefined && this.onTheWay[0].total <= total) {
      last = this.onTheWay.shift();
    }
    if (last) {
      this.adapt(last.ahead, this.now() - last.sentAt, gained);
    }
  }

  private adapt(ahead: number, took: number, gained: number): void {
    const measured = this.mustMeasure();
    if (this.shortest === null || took <= this.shortest || (measured && ahead <= this.minimum)) {
      this.shortest = took;
      this.shortestAt = this.now();
    }
    if (measured) {
      return; // sent before the window closed for the measurement, or the measurement itself
    }
    const waited = took - this.shortest;
    if (waited > QUEUEING_MS) {
      this.wasFull = true;
      this.current = Math.max(this.minimum, Math.min(this.current, Math.floor(ahead * ((this.shortest + QUEUEING_MS) / took))));
    } else if (waited < QUEUEING_MS / 2 && ahead >= this.current / 2) {
      this.current = Math.min(this.maximum, this.current + (this.wasFull ? Math.floor(gained / 8) : gained));
    }
  }

  private mustMeasure(): boolean {
    return this.shortest !== null && this.now() - this.shortestAt > MEASURE_INTERVAL_MS;
  }
}
