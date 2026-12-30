// SPDX-License-Identifier: AGPL-3.0-only
// Copyright (C) MK-ITSolutions and contributors

import { create } from "@bufbuild/protobuf";
import { FitAddon } from "@xterm/addon-fit";
import { Terminal } from "@xterm/xterm";
import { type SessionPayload, SessionPayloadSchema } from "./gen/mkits/v0/session_pb";

interface OpenShell {
  terminal: Terminal;
  fit: FitAddon;
  panel: HTMLElement;
  exited: boolean;
  elevated: boolean;
  /** Output bytes xterm.js has processed, and how many of them were acknowledged to the agent. */
  processed: number;
  acknowledged: number;
}

/** The agent sends at most 512 KiB of output ahead (ShellHandler.OutputWindow); acknowledge in steps well below that. */
export const SHELL_ACK_STEP = 64 * 1024;

/**
 * Most UTF-16 code units of terminal input per `ShellData`: at most 48 KiB in UTF-8, below the agents' 64 KiB limit
 * per message (`ShellHandler.MaxInputSize`). A larger paste used to go out as one message that the agent dropped
 * without a word.
 */
export const SHELL_INPUT_CHUNK = 16 * 1024;

/** Splits terminal input into pieces of at most `max` code units, never between the two halves of a surrogate pair. */
export function splitInput(data: string, max = SHELL_INPUT_CHUNK): string[] {
  if (!Number.isInteger(max) || max < 1) {
    throw new RangeError("splitInput: max must be a positive integer"); // 0 would never advance
  }
  const pieces: string[] = [];
  let start = 0;
  while (start < data.length) {
    let end = Math.min(start + max, data.length);
    const last = data.charCodeAt(end - 1);
    if (end < data.length && end - start > 1 && last >= 0xd800 && last <= 0xdbff) {
      end--; // a high surrogate goes with its low half into the next piece
    }
    pieces.push(data.slice(start, end));
    start = end;
  }
  return pieces;
}

/**
 * Remote shells in xterm.js (docs/protocol.md §5, channel SHELL). The agent decides which program runs; the viewer
 * only asks for the default shell. Output is written as bytes (UTF-8 with VT sequences), input is sent as typed.
 */
export class RemoteTerminals {
  private readonly shells = new Map<string, OpenShell>();
  private readonly encoder = new TextEncoder();
  private counter = 0;

  constructor(
    private readonly container: HTMLElement,
    private readonly send: (payload: SessionPayload) => void,
    private readonly t: (key: string) => string,
  ) {
    window.addEventListener("resize", () => {
      for (const [shellId, shell] of this.shells) {
        this.fit(shellId, shell);
      }
    });
  }

  /**
   * Opens a terminal panel and asks the agent for its default shell – with administrator/root rights if `elevated`
   * (ADR-0028; the agent refuses if it cannot elevate right now).
   */
  open(elevated = false): void {
    const shellId = `sh${++this.counter}`;
    const panel = document.createElement("div");
    panel.className = "viewer-terminal";

    const header = document.createElement("div");
    header.className = "viewer-terminal-header";
    const title = document.createElement("span");
    title.textContent = `${this.t(elevated ? "Viewer_TerminalElevated" : "Viewer_Terminal")} ${this.counter}`;
    if (elevated) {
      panel.classList.add("elevated");
    }
    const close = document.createElement("button");
    close.type = "button";
    close.className = "secondary";
    close.textContent = this.t("Viewer_TerminalClose");
    close.addEventListener("click", () => this.close(shellId));
    header.append(title, close);

    const host = document.createElement("div");
    host.className = "viewer-terminal-host";
    panel.append(header, host);
    this.container.append(panel);
    this.container.hidden = false;

    const terminal = new Terminal({ cursorBlink: true, fontSize: 13, scrollback: 5000, convertEol: false });
    const fit = new FitAddon();
    terminal.loadAddon(fit);
    terminal.open(host);
    fit.fit();
    terminal.onData((data) => {
      for (const piece of splitInput(data)) {
        this.send(create(SessionPayloadSchema, { body: { case: "shellData", value: { shellId, data: this.encoder.encode(piece) } } }));
      }
    });
    terminal.focus();

    const shell: OpenShell = { terminal, fit, panel, exited: false, elevated, processed: 0, acknowledged: 0 };
    this.shells.set(shellId, shell);
    this.send(create(SessionPayloadSchema, { body: { case: "shellOpen", value: { shellId, type: "", cols: terminal.cols, rows: terminal.rows, elevated } } }));
  }

  handle(payload: SessionPayload): void {
    switch (payload.body.case) {
      case "shellData": {
        const shellId = payload.body.value.shellId;
        const shell = this.shells.get(shellId);
        if (!shell) {
          break;
        }
        const length = payload.body.value.data.length;
        // Acknowledged once xterm.js has processed it: a flood of output waits on the agent, not in this tab.
        shell.terminal.write(payload.body.value.data, () => {
          shell.processed += length;
          if (shell.processed - shell.acknowledged >= SHELL_ACK_STEP) {
            shell.acknowledged = shell.processed;
            this.send(create(SessionPayloadSchema, { body: { case: "shellAck", value: { shellId, received: BigInt(shell.processed) } } }));
          }
        });
        break;
      }
      case "shellExit": {
        const shell = this.shells.get(payload.body.value.shellId);
        if (shell && !shell.exited) {
          shell.exited = true;
          const code = payload.body.value.exitCode;
          const refused = this.t(shell.elevated ? "Viewer_TerminalElevatedRefused" : "Viewer_TerminalRefused");
          shell.terminal.write(`\r\n\x1b[2m[${code === -1 ? refused : `${this.t("Viewer_TerminalExited")} ${code}`}]\x1b[0m\r\n`);
        }
        break;
      }
      default:
        break;
    }
  }

  /** The connection is gone: the agent closed this viewer's shells – mark them ended, keep their output readable. */
  lost(): void {
    for (const shell of this.shells.values()) {
      if (!shell.exited) {
        shell.exited = true;
        shell.terminal.write(`\r\n\x1b[2m[${this.t("Viewer_TerminalLost")}]\x1b[0m\r\n`);
      }
    }
  }

  private close(shellId: string): void {
    const shell = this.shells.get(shellId);
    if (!shell) {
      return;
    }
    if (!shell.exited) {
      this.send(create(SessionPayloadSchema, { body: { case: "shellExit", value: { shellId, exitCode: 0 } } }));
    }
    shell.terminal.dispose();
    shell.panel.remove();
    this.shells.delete(shellId);
    this.container.hidden = this.shells.size === 0;
  }

  private fit(shellId: string, shell: OpenShell): void {
    const before = `${shell.terminal.cols}x${shell.terminal.rows}`;
    shell.fit.fit();
    if (!shell.exited && before !== `${shell.terminal.cols}x${shell.terminal.rows}`) {
      this.send(create(SessionPayloadSchema, { body: { case: "shellResize", value: { shellId, cols: shell.terminal.cols, rows: shell.terminal.rows } } }));
    }
  }
}
