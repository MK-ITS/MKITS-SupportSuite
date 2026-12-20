// SPDX-License-Identifier: AGPL-3.0-only
// Copyright (C) MK-ITSolutions and contributors

import { createHmac } from "node:crypto";
import { readFileSync, writeFileSync, existsSync } from "node:fs";
import { join } from "node:path";
import { expect, type Page } from "@playwright/test";

/** The admin created by the setup spec; the TOTP key is stored so later specs can sign in with two factors. */
export const admin = {
  userName: "e2e-admin",
  email: "e2e-admin@example.test",
  displayName: "E2E Admin",
  password: "e2e-correct-horse-battery",
};

// Outside test-results/ (Playwright empties that folder at the start of a run); git-ignored.
const stateFile = join(import.meta.dirname, "..", ".e2e-state.json");

interface State {
  totpKey: string;
  /** The last 30-second step a code was used for: the server accepts every code only once. */
  lastStep?: number;
}

export function saveState(state: State): void {
  writeFileSync(stateFile, JSON.stringify(state));
}

export function loadState(): State {
  if (!existsSync(stateFile)) {
    throw new Error("Run the setup spec first (it creates the admin).");
  }

  return JSON.parse(readFileSync(stateFile, "utf8")) as State;
}

/**
 * A TOTP code that was not used yet: the server accepts each code only once, so after a sign-in in the same 30-second
 * step this waits for the next one (at most 30 s). Remembers the step in the state file.
 */
export async function freshTotp(key: string): Promise<string> {
  const state = existsSync(stateFile) ? loadState() : { totpKey: key };
  const lastStep = state.totpKey === key ? (state.lastStep ?? -1) : -1;
  let step = Math.floor(Date.now() / 30_000);
  if (step <= lastStep) {
    await new Promise((resolve) => setTimeout(resolve, (lastStep + 1) * 30_000 - Date.now() + 250));
    step = Math.floor(Date.now() / 30_000);
  }

  saveState({ totpKey: key, lastStep: step });
  return totp(key, step * 30_000);
}

/** RFC 6238 TOTP (SHA-1, 6 digits, 30 s) from the Base32 key the server shows. */
export function totp(base32Key: string, at: number = Date.now()): string {
  const alphabet = "ABCDEFGHIJKLMNOPQRSTUVWXYZ234567";
  const clean = base32Key.replace(/[\s=]/g, "").toUpperCase();
  let bits = "";
  for (const char of clean) {
    const value = alphabet.indexOf(char);
    if (value < 0) {
      throw new Error(`Invalid Base32 character ${char}`);
    }

    bits += value.toString(2).padStart(5, "0");
  }

  const key = Buffer.from(bits.match(/.{8}/g)!.map((b) => parseInt(b, 2)));
  const counter = Buffer.alloc(8);
  counter.writeBigUInt64BE(BigInt(Math.floor(at / 1000 / 30)));
  const hmac = createHmac("sha1", key).update(counter).digest();
  const offset = hmac[hmac.length - 1]! & 0x0f;
  const code = (hmac.readUInt32BE(offset) & 0x7fffffff) % 1_000_000;
  return code.toString().padStart(6, "0");
}

/** Writes browser console errors, page errors and failed requests to the test output (CI has no artifact access for some readers). */
export function logBrowserProblems(page: Page): void {
  page.on("console", (message) => {
    if (message.type() === "error" || message.type() === "warning") {
      console.log(`[browser ${message.type()}] ${message.text()}`);
    }
  });
  page.on("pageerror", (error) => console.log(`[page error] ${error.message}`));
  page.on("requestfailed", (request) => console.log(`[request failed] ${request.method()} ${request.url()} ${request.failure()?.errorText ?? ""}`));
  page.on("response", (response) => {
    if (response.status() >= 400) {
      console.log(`[http ${response.status()}] ${response.request().method()} ${response.url()}`);
    }
  });
}

/**
 * Opens an interactive (Blazor Server) page and waits until its circuit is up: until then the page is only
 * prerendered, and a form would be posted the classic way (and refused).
 */
export async function openInteractive(page: Page, path: string): Promise<void> {
  const circuit = page.waitForEvent("websocket", (socket) => socket.url().includes("/_blazor"));
  await page.goto(path);
  const socket = await circuit;
  // Handshake, circuit start and the first render batch arrive as separate frames.
  for (let i = 0; i < 3; i++) {
    await socket.waitForEvent("framereceived", { timeout: 15_000 });
  }

  await page.waitForTimeout(250); // event handlers are attached right after the render batch
}

/** Clicks the submit button of the form that contains the field with the given id (pages may have other forms). */
export async function submitFormOf(page: Page, fieldId: string): Promise<void> {
  await page.locator(`form:has(#${fieldId}) button[type=submit]`).first().click();
}

/** Signs the admin in, including the TOTP step. */
export async function signInAsAdmin(page: Page): Promise<void> {
  await page.goto("/account/login");
  await page.locator("#username").fill(admin.userName);
  await page.locator("#password").fill(admin.password);
  await submitFormOf(page, "password");
  await page.waitForURL(/\/account\/login-2fa/);
  await page.locator("#code").fill(await freshTotp(loadState().totpKey));
  await submitFormOf(page, "code");
  await expect(page).not.toHaveURL(/\/account\/login/);
}
