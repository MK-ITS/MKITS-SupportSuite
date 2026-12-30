// SPDX-License-Identifier: AGPL-3.0-only
// Copyright (C) MK-ITSolutions and contributors

import { expect, test } from "@playwright/test";
import { openInteractive, signInAsAdmin, submitFormOf } from "./support";

test("pages need a login, and every response carries the security headers", async ({ page }) => {
  const response = await page.goto("/sessions");
  await expect(page).toHaveURL(/\/account\/login/);
  const headers = response!.headers();
  expect(headers["content-security-policy"]).toContain("default-src");
  expect(headers["x-content-type-options"]).toBe("nosniff");
});

test("the portal follows the browser language", async ({ browser }) => {
  for (const [locale, lang] of [["de-DE", "de"], ["en-US", "en"]] as const) {
    const context = await browser.newContext({ locale });
    try {
      const page = await context.newPage();
      await page.goto("/portal/code");
      await expect(page.locator("html")).toHaveAttribute("lang", lang);
    } finally {
      await context.close();
    }
  }
});

test("the admin pages open", async ({ page }) => {
  await signInAsAdmin(page);
  for (const path of ["/admin/users", "/admin/devices", "/admin/ip-bans", "/admin/audit", "/admin/settings", "/account/manage"]) {
    const response = await page.goto(path);
    expect(response?.status(), path).toBe(200);
    await expect(page.locator("h1").first(), path).toBeVisible();
    await expect(page.getByRole("alert"), path).toHaveCount(0);
  }
});

test("an admin cannot ban the address they are working from", async ({ page }) => {
  test.setTimeout(90_000); // up to one wait for a fresh TOTP step
  await signInAsAdmin(page);
  await openInteractive(page, "/admin/ip-bans");

  await page.locator("#ban-network").fill("127.0.0.1");
  await submitFormOf(page, "ban-network");
  await expect(page.getByRole("alert")).toContainText("address you are working from");

  await page.locator("#ban-network").fill("198.51.100.77/24"); // an address inside the network stands for the network
  await submitFormOf(page, "ban-network");
  await expect(page.getByRole("alert")).toHaveCount(0);
  await expect(page.locator("td", { hasText: "198.51.100.0/24" })).toBeVisible();
});
