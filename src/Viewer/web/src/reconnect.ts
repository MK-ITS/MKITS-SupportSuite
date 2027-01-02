// SPDX-License-Identifier: AGPL-3.0-only
// Copyright (C) MK-ITSolutions and contributors

/** What fetching a fresh ticket gave: a ticket, "gone" (session ended or not allowed – stop) or "retry" (network). */
export type TicketResult = { ticket: string } | "gone" | "retry";

/** Waits between attempts; the last one repeats. */
export const RECONNECT_DELAYS_MS = [1_000, 2_000, 5_000, 10_000, 15_000];
/** Gives up after this long without a working connection (the server ends a session without viewer after a while). */
export const RECONNECT_GIVE_UP_MS = 3 * 60 * 1000;

/**
 * Reconnects the browser viewer after a lost connection (Wi-Fi switch, sleeping laptop): fetches a fresh one-time
 * ticket from the server (the page's ticket is used up) and connects again, with growing waits. It stops when the
 * server says the session is gone, when the connection works again ({@link connected}), or after
 * {@link RECONNECT_GIVE_UP_MS}. A new connection is a new supporter connection: the customer may be asked again.
 */
export class Reconnector {
  private attempt = 0;
  private since: number | null = null;
  private timer: ReturnType<typeof setTimeout> | null = null;
  private stopped = false;

  constructor(
    private readonly fetchTicket: () => Promise<TicketResult>,
    private readonly connect: (ticket: string) => void,
    private readonly gaveUp: () => void,
  ) {}

  /** The connection was lost: try again after the next wait (unless an attempt is already scheduled). */
  lost(): void {
    if (this.stopped || this.timer !== null) {
      return;
    }
    this.since ??= performance.now();
    if (this.giveUpIfTooLate()) {
      return;
    }
    const delay = RECONNECT_DELAYS_MS[Math.min(this.attempt, RECONNECT_DELAYS_MS.length - 1)]!;
    this.attempt++;
    this.timer = setTimeout(() => {
      this.timer = null;
      void this.tryOnce();
    }, delay);
  }

  /**
   * The network is back (the browser's `online` event, e.g. after waking up or joining Wi-Fi): try now instead of
   * sitting out the rest of a wait of up to 15 seconds. Nothing happens unless an attempt is waiting.
   */
  nudge(): void {
    if (this.stopped || this.timer === null) {
      return;
    }
    clearTimeout(this.timer);
    this.timer = null;
    void this.tryOnce();
  }

  /** The server answered on the new connection: the next loss starts with the shortest wait again. */
  connected(): void {
    this.attempt = 0;
    this.since = null;
  }

  /** No more attempts (the session ended, or the server refused for good). */
  stop(): void {
    this.stopped = true;
    if (this.timer !== null) {
      clearTimeout(this.timer);
      this.timer = null;
    }
  }

  private giveUpIfTooLate(): boolean {
    if (this.since !== null && performance.now() - this.since >= RECONNECT_GIVE_UP_MS) {
      this.stop();
      this.gaveUp();
      return true;
    }
    return false;
  }

  private async tryOnce(): Promise<void> {
    if (this.giveUpIfTooLate()) {
      return; // the wait ended past the deadline: no further attempt
    }
    let result: TicketResult;
    try {
      result = await this.fetchTicket();
    } catch {
      result = "retry";
    }
    if (this.stopped) {
      return;
    }
    if (result === "gone") {
      this.stop();
      this.gaveUp();
    } else if (result === "retry") {
      this.lost();
    } else {
      this.connect(result.ticket); // a failure closes it again, which calls lost()
    }
  }
}
