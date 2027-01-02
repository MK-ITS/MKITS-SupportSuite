// SPDX-License-Identifier: AGPL-3.0-only
// Copyright (C) MK-ITSolutions and contributors

import { expect, test } from "@playwright/test";
import { freshTotp, loadState, openInteractive, signInAsAdmin, submitFormOf } from "./support";

test("changing users needs a fresh second-factor confirmation", async ({ page }) => {
  test.setTimeout(120_000); // up to two waits for a fresh TOTP step
  await signInAsAdmin(page);
  await openInteractive(page, "/admin/users");

  await page.locator("#new-username").fill("stepup-e2e");
  await page.locator("#new-email").fill("stepup-e2e@example.test");
  await submitFormOf(page, "new-username");

  // The action waits for the confirmation; a wrong code is refused and the dialog stays.
  const dialog = page.getByRole("dialog");
  await expect(dialog).toBeVisible();
  await dialog.locator("#step-up-code").fill("abc123"); // never a valid code (not a number, not a recovery code)
  await dialog.locator("button[type=submit]").click();
  await expect(dialog.getByRole("alert")).toBeVisible();

  await dialog.locator("#step-up-code").fill(await freshTotp(loadState().totpKey));
  await dialog.locator("button[type=submit]").click();
  await expect(dialog).toHaveCount(0);
  await expect(page.getByText("User created.")).toBeVisible();

  // The confirmation covers the next changes as well: rename the user, then delete the account.
  const row = page.locator("tr", { hasText: "stepup-e2e" });
  await row.getByRole("button", { name: "Edit" }).click();
  await page.locator("#edit-displayname").fill("Renamed in E2E");
  await submitFormOf(page, "edit-displayname");
  await expect(row).toContainText("Renamed in E2E");
  await expect(page.locator("#edit-displayname")).toHaveCount(0);

  await row.getByRole("button", { name: "Delete" }).click();
  await expect(row).toBeVisible(); // asks first
  await row.getByRole("button", { name: "Really delete?" }).click();
  await expect(row).toHaveCount(0);
  await page.goto("/admin/audit");
  await expect(page.getByText("stepup-e2e (deleted)").first()).toBeVisible();
});
