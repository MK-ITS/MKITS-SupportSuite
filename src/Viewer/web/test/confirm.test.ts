// SPDX-License-Identifier: AGPL-3.0-only
// @vitest-environment happy-dom
// Copyright (C) MK-ITSolutions and contributors

import { afterEach, beforeEach, describe, expect, it, vi } from "vitest";
import { CONFIRM_WINDOW_MS, confirmTwice } from "../src/confirm";

describe("confirmTwice", () => {
  beforeEach(() => vi.useFakeTimers());
  afterEach(() => vi.useRealTimers());

  const button = () => {
    const element = document.createElement("button");
    element.textContent = "End session";
    return element;
  };

  it("asks on the first click and acts on the second", () => {
    const end = button();
    const action = vi.fn();
    confirmTwice(end, "Really end?", action);

    end.click();
    expect(action).not.toHaveBeenCalled();
    expect(end.textContent).toBe("Really end?");

    end.click();
    expect(action).toHaveBeenCalledTimes(1);
    expect(end.textContent).toBe("End session");
  });

  it("takes the question of the moment of the first click", () => {
    const end = button();
    let colleagues = 0;
    confirmTwice(end, () => (colleagues > 0 ? "End for everybody?" : "Really end?"), vi.fn());

    colleagues = 1;
    end.click();
    expect(end.textContent).toBe("End for everybody?");
  });

  it("goes back to normal when the second click does not come in time", () => {
    const end = button();
    const action = vi.fn();
    confirmTwice(end, "Really end?", action);

    end.click();
    vi.advanceTimersByTime(CONFIRM_WINDOW_MS + 1);
    expect(end.textContent).toBe("End session");

    end.click(); // a new first click, not a confirmation
    expect(action).not.toHaveBeenCalled();
  });
});
