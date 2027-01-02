// SPDX-License-Identifier: AGPL-3.0-only
// Copyright (C) MK-ITSolutions and contributors

import { create } from "@bufbuild/protobuf";
import { appendBounded, clip, MAX_CHAT_AUTHOR, MAX_CHAT_TEXT } from "./chat";
import { SessionStatus } from "./gen/mkits/v0/frame_pb";
import { type SessionPayload, SessionPayloadSchema, SpecialKeyKind } from "./gen/mkits/v0/session_pb";
import { RemoteDisplay } from "./display";
import { FileTransfers, MAX_RECEIVE_SIZE, fileFailureText } from "./files";
import { confirmTwice } from "./confirm";
import { endWarnings } from "./ending";
import { Fullscreen } from "./fullscreen";
import { formatSize, formatText, MAX_TYPED_TEXT, typeableText } from "./text";
import { UnreadTitle } from "./unread";
import { VideoFrameAssembler } from "./frames";
import type { OtherViewer, ParticipantsView } from "./participants";
import { Reconnector, type TicketResult } from "./reconnect";
import { RemoteTerminals } from "./terminal";
import "@xterm/xterm/css/xterm.css";
import { payloadFits, type SocketLike, ViewerSession } from "./session";

/**
 * Entry point of the viewer page (/sessions/{id}/view). The server renders the ticket, the session id and all
 * localized texts into the page; no inline script is needed (strict CSP).
 */

/** Files offered from one drop at most; each one waits for the customer's answer. */
const MAX_DROPPED_FILES = 10;
/** How long a reconnect waits for its ticket before the attempt counts as failed. */
const TICKET_TIMEOUT_MS = 15_000;

type Texts = Record<string, string>;

function element<T extends HTMLElement>(id: string): T {
  const found = document.getElementById(id);
  if (!found) {
    throw new Error(`#${id} missing`);
  }
  return found as T;
}

function readSetting(key: string): string | null {
  try {
    return localStorage.getItem(key);
  } catch {
    return null; // storage blocked (private mode, policy)
  }
}

function writeSetting(key: string, value: string): void {
  try {
    localStorage.setItem(key, value);
  } catch {
    // not remembered – the setting still applies to this session
  }
}

function start(): void {
  const root = element<HTMLElement>("viewer");
  const texts = JSON.parse(element<HTMLScriptElement>("viewer-texts").textContent ?? "{}") as Texts;
  const t = (key: string, fallback = key): string => texts[key] ?? fallback;

  const status = element<HTMLElement>("viewer-status");
  const code = element<HTMLElement>("viewer-code");
  const monitors = element<HTMLSelectElement>("viewer-monitor");
  const chatLog = element<HTMLOListElement>("viewer-chat-log");
  const chatForm = element<HTMLFormElement>("viewer-chat-form");
  const chatInput = element<HTMLInputElement>("viewer-chat-input");
  const remoteClipboard = element<HTMLButtonElement>("viewer-clipboard-copy");
  let lastRemoteClipboard: string | null = null;

  const setStatus = (text: string) => {
    status.textContent = text;
  };
  /** The customer's computer offers no screen (not shared yet or any more, nobody logged on). */
  let noScreen = false;
  /** The customer's Windows ignores input for the clicked window (a program with administrator rights). */
  let inputBlocked = false;
  /** Who else is in the session and who has mouse and keyboard; null with a server that does not say so (before 0.10). */
  let participants: ParticipantsView | null = null;
  const nameOf = (viewer: OtherViewer) => (viewer.sameUser ? t("Viewer_OwnOtherWindow") : viewer.name);
  const activeStatus = (): string => {
    if (noScreen) {
      return t("Viewer_NoScreen");
    }
    if (participants && !participants.hasControl) {
      if (participants.controller && participants.canTakeControl) {
        return formatText(t("Viewer_Watching"), nameOf(participants.controller));
      }
      return t(participants.canTakeControl ? "Viewer_Status_ACTIVE" : "Viewer_ViewOnly");
    }
    return t(inputBlocked ? "Viewer_InputBlocked" : "Viewer_Status_ACTIVE");
  };
  const takeControl = element<HTMLButtonElement>("viewer-control");
  const others = element<HTMLElement>("viewer-others");
  const showParticipants = () => {
    takeControl.hidden = !participants?.canTakeControl;
    others.hidden = !participants || participants.others.length === 0;
    others.textContent = participants ? formatText(t("Viewer_Others"), participants.others.map(nameOf).join(", ")) : "";
    // Buttons for what this supporter may not do on this device: the server drops it, and they did nothing at all.
    for (const button of root.querySelectorAll<HTMLButtonElement>("button[data-needs]")) {
      const needs = (button.dataset.needs ?? "").split(" ");
      button.hidden = participants !== null && !needs.every((p) => participants?.permissions.includes(p));
    }
  };

  // Set when the server explained why it closed (consent denied, session ended …): then no reconnect.
  // Every error the viewer can get is final for this page: the server refused (consent denied, session ended,
  // not authorized, rate limited) and closes, or the agent's key exchange failed verification – reconnecting would
  // ask the customer again or connect to an unverified agent.
  let refused = false;
  let reconnector: Reconnector | null = null; // created below
  const session = new ViewerSession(
    {
      status: (s, endReason) => {
        reconnector?.connected();
        if (s !== SessionStatus.ACTIVE) {
          noScreen = false; // both are announced anew with the next keys
          inputBlocked = false;
        }
        setStatus(s === SessionStatus.ACTIVE ? activeStatus() : t(`Viewer_Status_${SessionStatus[s]}`, SessionStatus[s]) + (endReason ? ` (${t(`Sessions_EndReason_${endReason}`, endReason)})` : ""));
        root.dataset.status = SessionStatus[s];
      },
      securityCode: (value) => {
        code.textContent = `${t("Viewer_SecurityCode")} ${value}`;
        code.hidden = false;
        // Start streaming once the keys exist (H.264 if the browser can decode it, else JPEG).
        void display.startStreaming();
      },
      participants: (view) => {
        participants = view;
        showParticipants();
        if (root.dataset.status === "ACTIVE") {
          setStatus(activeStatus());
        }
        if (view.takenOverBy) {
          addChat("ℹ", formatText(t("Viewer_ControlTaken"), nameOf(view.takenOverBy)));
        }
      },
      payload: (payload) => onPayload(payload),
      // The agent reconnected (new keys) or the connection closed: transfers in progress are lost – say so.
      keysReset: () => files.reset(),
      error: (errorCode) => {
        refused = true;
        // A code without its own text (a newer server) still reads as a sentence, not as a bare code.
        setStatus(t(`Viewer_Error_${errorCode}`, formatText(t("Viewer_Error_Generic", "{0}"), errorCode)));
      },
      closed: () => {
        files.reset();
        terminals.lost();
        code.hidden = true; // belongs to the old keys; the next connection has its own
        participants = null; // announced anew
        showParticipants();
        if (root.dataset.status === "ENDED" || refused) {
          reconnector?.stop();
          root.dataset.status = "CLOSED";
          return;
        }
        // Lost without an explanation (network switch, sleeping laptop): try again.
        root.dataset.status = "RECONNECTING";
        setStatus(t("Viewer_Reconnecting"));
        reconnector?.lost();
      },
    },
    (url, protocol) => new WebSocket(url, protocol) as unknown as SocketLike,
  );

  const canvas = element<HTMLCanvasElement>("viewer-canvas");
  const display = new RemoteDisplay(canvas, (payload) => void session.send(payload));
  // After a toolbar button the keyboard belongs to the remote screen again: left on the button, the next Enter or Space
  // would press it once more (another Ctrl+Alt+Del) instead of reaching the customer's computer.
  const backToScreen = () => canvas.focus({ preventScroll: true });

  // Browsers keep Ctrl+W, F5 and Back for themselves even while the remote screen has the focus: meant for the
  // customer's computer, they closed or reloaded this page and dropped the session at once. While connected, the
  // browser asks first.
  window.addEventListener("beforeunload", (e) => {
    if (session.ready) {
      e.preventDefault();
      e.returnValue = ""; // older browsers ask only with a return value
    }
  });

  takeControl.addEventListener("click", () => {
    session.takeControl();
    backToScreen();
  });

  const terminals = new RemoteTerminals(element<HTMLElement>("viewer-terminals"), (payload) => void session.send(payload), (key) => t(key));
  // Before the customer's computer is connected (or while reconnecting) the buttons and the chat did nothing at all –
  // a chosen file was dropped without a word. Now they say why.
  const ready = (): boolean => {
    if (!session.ready) {
      addChat("⚠", t("Viewer_NotConnected"));
    }
    return session.ready;
  };
  element<HTMLButtonElement>("viewer-terminal-open").addEventListener("click", () => {
    if (ready()) {
      terminals.open();
    }
  });
  element<HTMLButtonElement>("viewer-terminal-elevated").addEventListener("click", () => {
    if (ready()) {
      terminals.open(true);
    }
  });

  const progressItems = new Map<string, HTMLLIElement>();
  const unread = new UnreadTitle();
  const files = new FileTransfers((payload) => session.send(payload), {
    confirm: (name, size, withdrawn) => new Promise<boolean>((resolve) => {
      unread.note(); // the customer offers a file and waits for the answer
      const item = document.createElement("li");
      item.className = "file-offer";
      item.append(document.createTextNode(formatText(t("Viewer_FileOffered"), name, formatSize(size)) + " "));
      const accept = document.createElement("button");
      accept.type = "button";
      accept.textContent = t("Viewer_FileAccept");
      const decline = document.createElement("button");
      decline.type = "button";
      decline.className = "secondary";
      decline.textContent = t("Viewer_FileDecline");
      const answer = (value: boolean) => {
        accept.disabled = true;
        decline.disabled = true;
        resolve(value);
      };
      accept.addEventListener("click", () => answer(true));
      decline.addEventListener("click", () => answer(false));
      withdrawn.addEventListener("abort", () => answer(false)); // too late: the buttons no longer do anything
      item.append(accept, decline);
      appendBounded(chatLog, item);
      item.scrollIntoView({ block: "end" });
    }),
    received: (name, data, release) => {
      const url = URL.createObjectURL(data);
      const link = document.createElement("a");
      link.href = url;
      link.download = name;
      link.textContent = formatText(t("Viewer_FileDownload"), name);
      const item = document.createElement("li");
      item.append(link);
      appendBounded(chatLog, item);
      link.click();
      // Release the (possibly large) blob once the browser had time to start the download.
      setTimeout(() => {
        URL.revokeObjectURL(url);
        link.removeAttribute("href");
        release(); // no longer held: its bytes leave the memory budget
      }, 60_000);
    },
    progress: (name, done, total) => {
      let item = progressItems.get(name);
      if (!item) {
        item = document.createElement("li");
        progressItems.set(name, item);
        appendBounded(chatLog, item);
      }
      item.textContent = `${name}: ${Math.floor((done / Math.max(1, total)) * 100)} %`;
      if (done >= total) {
        progressItems.delete(name);
      }
    },
    failed: (name, reason) => addChat("⚠", fileFailureText((key) => texts[key], name, reason)),
    refused: (name, size, reason) =>
      addChat("⚠", formatText(t(reason === "too_large" ? "Viewer_FileTooLarge" : "Viewer_FileBusy"),
        name, formatSize(size), formatSize(MAX_RECEIVE_SIZE))),
  });

  const frames = new VideoFrameAssembler();
  const onPayload = (payload: SessionPayload) => {
    switch (payload.body.case) {
      case "videoFrame": {
        const frame = frames.add(payload.body.value); // large frames arrive in parts
        if (frame) {
          display.showFrame(frame);
        }
        break;
      }
      case "monitorList": {
        const list = payload.body.value.monitors;
        const shown = display.setMonitors(list);
        if (noScreen !== (list.length === 0)) {
          noScreen = list.length === 0;
          setStatus(activeStatus());
          if (noScreen) {
            display.clear(); // the last picture would look like a screen on which nothing happens
          }
        }
        monitors.replaceChildren(...list.map((m) => {
          const option = document.createElement("option");
          option.value = String(m.id);
          option.textContent = `${t("Viewer_Monitor")} ${m.name}${m.primary ? ` (${t("Viewer_Primary")})` : ""} – ${m.width}×${m.height}`;
          option.selected = m.id === shown;
          return option;
        }));
        monitors.hidden = list.length < 2;
        break;
      }
      case "inputStatus":
        inputBlocked = payload.body.value.blocked;
        setStatus(activeStatus());
        break;
      case "chatMessage":
        // A colleague's message to the customer, passed on by the agent: otherwise only the answers were seen here.
        addChat(payload.body.value.fromSupporter ? formatText(t("Viewer_ChatSupporter"), payload.body.value.author) : payload.body.value.author,
          payload.body.value.text);
        unread.note();
        break;
      case "chatNotShown":
        addChat("⚠", t("Viewer_ChatNotShown"));
        break;
      case "fileOffer":
      case "fileChunk":
      case "fileComplete":
      case "fileDecision":
      case "fileCancel":
      case "fileAck":
        void files.handle(payload);
        break;
      case "shellData":
      case "shellExit":
        terminals.handle(payload);
        break;
      case "clipboardText":
        lastRemoteClipboard = payload.body.value.text;
        if (remoteClipboard.hidden) {
          remoteClipboard.hidden = false;
          addChat("✓", t("Viewer_ClipboardReceived")); // the button appeared without a word (the desktop viewer says it)
        }
        break;
      default:
        break;
    }
  };

  const addChat = (author: string, text: string) => {
    const item = document.createElement("li");
    const name = document.createElement("strong");
    name.textContent = `${clip(author, MAX_CHAT_AUTHOR)}: `;
    item.append(name, document.createTextNode(clip(text, MAX_CHAT_TEXT))); // text nodes only – never innerHTML with remote content
    appendBounded(chatLog, item);
    item.scrollIntoView({ block: "end" });
  };

  monitors.addEventListener("change", () => display.selectMonitor(Number(monitors.value)));

  // Quality and scaling are this supporter's preferences: remembered in this browser only (best effort).
  const quality = element<HTMLSelectElement>("viewer-quality");
  quality.value = readSetting("mkits.viewer.quality") ?? "balanced";
  if (quality.selectedIndex < 0) {
    quality.value = "balanced";
  }
  display.setQuality(quality.value);
  quality.addEventListener("change", () => {
    display.setQuality(quality.value);
    writeSetting("mkits.viewer.quality", quality.value);
  });

  const actualSize = element<HTMLButtonElement>("viewer-actual-size");
  const stage = element<HTMLElement>("viewer-stage");
  const applyScale = (actual: boolean) => {
    stage.classList.toggle("actual-size", actual);
    actualSize.setAttribute("aria-pressed", String(actual));
  };
  applyScale(readSetting("mkits.viewer.actualSize") === "true");
  actualSize.addEventListener("click", () => {
    const actual = !stage.classList.contains("actual-size");
    applyScale(actual);
    writeSetting("mkits.viewer.actualSize", String(actual));
    backToScreen();
  });

  new Fullscreen(root, element<HTMLButtonElement>("viewer-fullscreen"), backToScreen).attach();

  for (const button of root.querySelectorAll<HTMLButtonElement>("button[data-special]")) {
    button.addEventListener("click", () => {
      const kind = SpecialKeyKind[button.dataset.special as keyof typeof SpecialKeyKind];
      if (kind !== undefined) {
        void session.send(create(SessionPayloadSchema, { body: { case: "specialKey", value: { kind } } }));
        backToScreen();
      }
    });
  }

  // The status changes when the server confirms. Without a connection the session ends after the reconnect, which is
  // tried at once – not joined again, as if nobody had clicked.
  const endConfirmText = () => t(participants?.others.some((o) => !o.sameUser) ? "Viewer_EndConfirmAll" : "Viewer_EndConfirm");
  confirmTwice(element<HTMLButtonElement>("viewer-end"), endConfirmText, () => {
    session.end();
    reconnector?.nudge();
  });

  element<HTMLButtonElement>("viewer-clipboard-send").addEventListener("click", async () => {
    if (!ready()) {
      return;
    }
    try {
      // Notes go to the chat like file problems: in the status line they replaced "Connected" until the next change,
      // as if the connection had changed. An empty clipboard used to send nothing without a word.
      const text = await navigator.clipboard.readText(); // may wait for the browser's permission question
      if (!text) {
        addChat("⚠", t("Viewer_ClipboardEmpty"));
        return;
      }
      if (!ready()) {
        return; // the connection went while the browser asked
      }
      const payload = create(SessionPayloadSchema, { body: { case: "clipboardText", value: { text } } });
      if (payloadFits(payload)) {
        await session.send(payload);
      } else {
        addChat("⚠", t("Viewer_ClipboardTooLarge"));
      }
    } catch {
      addChat("⚠", t("Viewer_ClipboardDenied"));
    }
  });

  // Login screens, UAC and other secure prompts take no pasted text: type it key by key instead (text mode).
  element<HTMLButtonElement>("viewer-clipboard-type").addEventListener("click", async () => {
    if (!ready()) {
      return;
    }
    backToScreen(); // first, so no way out of here leaves the keyboard on this button (Enter would type again)
    let text: string;
    try {
      text = typeableText(await navigator.clipboard.readText()); // may wait for the browser's permission question
    } catch {
      addChat("⚠", t("Viewer_ClipboardDenied"));
      return;
    }
    if (!text) {
      addChat("⚠", t("Viewer_ClipboardEmpty"));
      return;
    }
    if (text.length > MAX_TYPED_TEXT) {
      addChat("⚠", formatText(t("Viewer_TypeTooLong"), String(MAX_TYPED_TEXT)));
      return;
    }
    if (!ready()) {
      return; // the connection went while the browser asked
    }
    void session.send(create(SessionPayloadSchema, { body: { case: "keyEvent", value: { code: "", key: text, down: true, modifiers: 0, textMode: true } } }));
  });

  remoteClipboard.addEventListener("click", async () => {
    if (lastRemoteClipboard !== null) {
      try {
        await navigator.clipboard.writeText(lastRemoteClipboard);
        addChat("✓", t("Viewer_ClipboardCopied")); // nothing on screen showed that it worked
      } catch {
        addChat("⚠", t("Viewer_ClipboardDenied"));
      }
    }
  });

  const fileInput = element<HTMLInputElement>("viewer-file-input");
  element<HTMLButtonElement>("viewer-file-send").addEventListener("click", () => {
    if (ready()) {
      fileInput.click();
    }
  });
  const sendFile = async (file: File) => {
    addChat(t("Viewer_ChatYou"), formatText(t("Viewer_FileOffering"), file.name));
    const sent = await files.upload(file);
    addChat(t("Viewer_ChatYou"), formatText(t(sent ? "Viewer_FileSent" : "Viewer_FileNotSent"), file.name));
  };
  fileInput.addEventListener("change", async () => {
    const file = fileInput.files?.[0];
    fileInput.value = "";
    if (!file || !ready()) {
      return; // the connection went while the file was chosen
    }
    await sendFile(file);
  });

  // Files dragged onto the viewer are offered to the customer, one after the other. Without this the browser opened a
  // dropped file in place of the viewer – leaving the session.
  const carriesFiles = (e: DragEvent) => e.dataTransfer?.types.includes("Files") === true;
  root.addEventListener("dragover", (e) => {
    if (carriesFiles(e)) {
      e.preventDefault();
      e.dataTransfer!.dropEffect = "copy";
      root.classList.add("drop-target");
    } else if (e.dataTransfer && !(e.target instanceof HTMLInputElement)) {
      // A link or text dropped outside the chat field would make the browser leave the viewer for it.
      e.preventDefault();
      e.dataTransfer.dropEffect = "none";
    }
  });
  root.addEventListener("dragleave", (e) => {
    if (e.relatedTarget === null || !root.contains(e.relatedTarget as Node)) {
      root.classList.remove("drop-target");
    }
  });
  root.addEventListener("drop", async (e) => {
    root.classList.remove("drop-target");
    if (!carriesFiles(e)) {
      if (!(e.target instanceof HTMLInputElement)) {
        e.preventDefault(); // a link or text dropped anywhere but the chat field must not open in place of the viewer
      }
      return;
    }
    e.preventDefault();
    // Folders arrive as files that cannot be read; tell the supporter instead of reporting each as a failed transfer.
    const items = [...(e.dataTransfer?.items ?? [])].filter((item) => item.kind === "file");
    const folders = items.filter((item) => item.webkitGetAsEntry?.()?.isDirectory === true).length;
    const dropped = items.flatMap((item) => {
      const file = item.webkitGetAsEntry?.()?.isDirectory === true ? null : item.getAsFile();
      return file ? [file] : [];
    });
    if (folders > 0) {
      addChat("⚠", t("Viewer_FolderNotSent"));
    }
    if (dropped.length === 0 || !ready()) {
      return;
    }
    if (dropped.length > MAX_DROPPED_FILES) {
      // Said first: the files are offered one after the other, each waiting for the customer.
      addChat("⚠", formatText(t("Viewer_FileTooMany"), String(MAX_DROPPED_FILES)));
    }
    for (const file of dropped.slice(0, MAX_DROPPED_FILES)) {
      if (!ready()) {
        break; // the connection went: the rest is not offered
      }
      await sendFile(file);
    }
  });

  chatForm.addEventListener("submit", (e) => {
    e.preventDefault();
    const text = chatInput.value.trim();
    if (!text || !ready()) {
      return; // the text stays in the field for later
    }
    chatInput.value = "";
    addChat(t("Viewer_ChatYou"), text);
    void session.send(create(SessionPayloadSchema, { body: { case: "chatMessage", value: { author: root.dataset.supporter ?? "", text, timestampMs: BigInt(Date.now()) } } }));
  });

  const wsUrl = new URL(root.dataset.ws ?? "/ws/viewer", window.location.href);
  wsUrl.protocol = wsUrl.protocol === "http:" ? "ws:" : "wss:";
  setStatus(t("Viewer_Connecting"));
  const deviceKey = root.dataset.deviceKey ? Uint8Array.from(atob(root.dataset.deviceKey), (c) => c.charCodeAt(0)) : undefined;
  const sessionId = root.dataset.sessionId ?? "";
  // The page's ticket is used up after the first connection. A reconnect uses the server's resume token, so the customer
  // is not asked again; if that is not accepted any more, the next attempt gets a fresh ticket.
  const fetchTicket = async (): Promise<TicketResult> => {
    if (session.canResume) {
      return { ticket: "" };
    }
    const response = await fetch(new URL("ticket", window.location.href), {
      credentials: "same-origin",
      cache: "no-store",
      signal: AbortSignal.timeout(TICKET_TIMEOUT_MS), // a request that hangs would stop all further attempts
    });
    if (response.redirected) {
      return "gone"; // signed out meanwhile: the login page answered
    }
    if (response.ok) {
      return { ticket: ((await response.json()) as { ticket: string }).ticket };
    }
    return response.status === 404 || response.status === 403 ? "gone" : "retry";
  };
  reconnector = new Reconnector(
    fetchTicket,
    (ticket) => {
      setStatus(t("Viewer_Connecting"));
      session.connect(wsUrl.toString(), ticket, sessionId, deviceKey);
    },
    () => {
      root.dataset.status = "CLOSED";
      setStatus(t("Viewer_Closed"));
    },
  );
  window.addEventListener("online", () => {
    reconnector?.nudge();
    session.probe(); // another network: the open connection is usually dead without the browser noticing
  });

  // The server ends a session at its maximum duration; say so before, not only when it is over.
  if (root.dataset.endsInMs !== undefined) {
    for (const warning of endWarnings(Number(root.dataset.endsInMs))) {
      setTimeout(() => {
        if (root.dataset.status !== "ENDED" && root.dataset.status !== "CLOSED") {
          addChat("⚠", formatText(t("Viewer_EndsSoon"), String(warning.minutes)));
          unread.note();
        }
      }, warning.atMs);
    }
  }
  session.connect(wsUrl.toString(), root.dataset.ticket ?? "", sessionId, deviceKey);
}

if (document.readyState === "loading") {
  document.addEventListener("DOMContentLoaded", start);
} else {
  start();
}
