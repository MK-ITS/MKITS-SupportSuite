// SPDX-License-Identifier: AGPL-3.0-only
// Copyright (C) MK-ITSolutions and contributors

import { afterEach, beforeEach, describe, expect, it, vi } from "vitest";
import { RECONNECT_DELAYS_MS, RECONNECT_GIVE_UP_MS, Reconnector, type TicketResult } from "../src/reconnect";

describe("Reconnector", () => {
  beforeEach(() => vi.useFakeTimers());
  afterEach(() => vi.useRealTimers());

  function setup(answers: TicketResult[]) {
    const connected: string[] = [];
    let gaveUp = 0;
    const fetchTicket = vi.fn(async () => answers.shift() ?? "retry");
    const reconnector = new Reconnector(fetchTicket, (ticket) => connected.push(ticket), () => gaveUp++);
    return { reconnector, connected, fetchTicket, gaveUp: () => gaveUp };
  }

  it("tries at once when the network is back instead of sitting out the wait", async () => {
    const { reconnector, connected, fetchTicket } = setup(["retry", { ticket: "t1" }]);

    reconnector.nudge(); // nothing waiting: nothing happens
    expect(fetchTicket).not.toHaveBeenCalled();

    reconnector.lost();
    await vi.advanceTimersByTimeAsync(RECONNECT_DELAYS_MS[0]!); // first attempt fails, the next waits longer
    expect(fetchTicket).toHaveBeenCalledTimes(1);

    reconnector.nudge();
    await vi.advanceTimersByTimeAsync(0);
    expect(connected).toEqual(["t1"]);
  });

  it("does not give up early when the computer's clock is set forward", async () => {
    const { reconnector, connected, gaveUp } = setup([{ ticket: "t1" }]);

    reconnector.lost();
    vi.setSystemTime(Date.now() + 2 * RECONNECT_GIVE_UP_MS);
    await vi.advanceTimersByTimeAsync(RECONNECT_DELAYS_MS[0]!);

    expect(gaveUp()).toBe(0);
    expect(connected).toEqual(["t1"]);
  });

  it("connects with a fresh ticket after the first wait", async () => {
    const { reconnector, connected, fetchTicket } = setup([{ ticket: "t1" }]);

    reconnector.lost();
    await vi.advanceTimersByTimeAsync(RECONNECT_DELAYS_MS[0]! - 1);
    expect(fetchTicket).not.toHaveBeenCalled();
    await vi.advanceTimersByTimeAsync(1);

    expect(connected).toEqual(["t1"]);
  });

  it("waits longer after each failed attempt and starts over once connected", async () => {
    const { reconnector, connected, fetchTicket } = setup(["retry", { ticket: "t2" }, { ticket: "t3" }]);

    reconnector.lost();
    await vi.advanceTimersByTimeAsync(RECONNECT_DELAYS_MS[0]!); // network error: tries again
    expect(fetchTicket).toHaveBeenCalledTimes(1);
    await vi.advanceTimersByTimeAsync(RECONNECT_DELAYS_MS[1]! - 1);
    expect(connected).toEqual([]);
    await vi.advanceTimersByTimeAsync(1);
    expect(connected).toEqual(["t2"]);

    reconnector.connected();
    reconnector.lost();
    await vi.advanceTimersByTimeAsync(RECONNECT_DELAYS_MS[0]!);
    expect(connected).toEqual(["t2", "t3"]);
  });

  it("stops when the session is gone", async () => {
    const { reconnector, connected, gaveUp } = setup(["gone"]);

    reconnector.lost();
    await vi.advanceTimersByTimeAsync(RECONNECT_DELAYS_MS[0]!);
    reconnector.lost();
    await vi.advanceTimersByTimeAsync(60_000);

    expect(connected).toEqual([]);
    expect(gaveUp()).toBe(1);
  });

  it("gives up after a while without a working connection", async () => {
    const { reconnector, gaveUp } = setup([]);

    reconnector.lost();
    for (let elapsed = 0; elapsed <= RECONNECT_GIVE_UP_MS + 20_000; elapsed += 1_000) {
      await vi.advanceTimersByTimeAsync(1_000);
    }

    expect(gaveUp()).toBe(1);
  });

  it("makes no attempt whose wait ends past the deadline", async () => {
    const { reconnector, fetchTicket, gaveUp } = setup([]);

    reconnector.lost(); // retries every attempt ("retry")
    await vi.advanceTimersByTimeAsync(RECONNECT_GIVE_UP_MS - 1_000);
    const before = fetchTicket.mock.calls.length;
    await vi.advanceTimersByTimeAsync(30_000);

    expect(fetchTicket.mock.calls.length).toBe(before);
    expect(gaveUp()).toBe(1);
  });

  it("does nothing after stop", async () => {
    const { reconnector, fetchTicket } = setup([{ ticket: "t" }]);

    reconnector.lost();
    reconnector.stop();
    await vi.advanceTimersByTimeAsync(60_000);

    expect(fetchTicket).not.toHaveBeenCalled();
  });
});
