// SPDX-License-Identifier: AGPL-3.0-only
// Copyright (C) MK-ITSolutions and contributors

import { create } from "@bufbuild/protobuf";
import { type FileChunk, type FileOffer, type SessionPayload, SessionPayloadSchema } from "./gen/mkits/v0/session_pb";
import { Sha256 } from "./sha256";
import { formatText } from "./text";
import { AdaptiveWindow } from "./window";

export const CHUNK_SIZE = 64 * 1024;
/** Chunks on a slow link: one of 64 KiB alone would take half a second on 1 Mbit/s. */
export const SMALL_CHUNK_SIZE = 16 * 1024;
/**
 * Received files are assembled in memory before download – keep that bounded: one file, and all files being received or
 * asked about together (three files of 2 GiB at once would exhaust the tab).
 */
export const MAX_RECEIVE_SIZE = 2 * 1024 * 1024 * 1024;
/** Open questions and running downloads together, as in the desktop viewer: a flood of offers must not flood the chat. */
export const MAX_CONCURRENT_INCOMING = 3;
/** An upload waits this long for the customer's decision – mirrors TransferFiles.DecisionTimeout. */
export const DECISION_TIMEOUT_MS = 2 * 60 * 1000;
/**
 * The supporter is asked a little shorter (TransferFiles.QuestionTimeout): an answer given at the last moment must still
 * reach the customer's side while it waits, or network delay turns a late "accept" into a download that never starts.
 */
export const QUESTION_TIMEOUT_MS = DECISION_TIMEOUT_MS - 10 * 1000;
/** Most bytes sent ahead of the customer's acknowledgment (`FileAck`) – mirrors TransferFiles.AckWindow. */
export const ACK_WINDOW = 2 * 1024 * 1024;

/** The window of one upload: less than {@link ACK_WINDOW} on a slow link – mirrors OutgoingTransfer. */
export function uploadWindow(now?: () => number): AdaptiveWindow {
  return new AdaptiveWindow(2 * SMALL_CHUNK_SIZE, 4 * SMALL_CHUNK_SIZE, ACK_WINDOW, now);
}
/** An upload gives up (reason `timeout`) when no acknowledgment arrives for this long. */
export const ACK_TIMEOUT_MS = 60 * 1000;
/**
 * After `fileComplete` an upload waits this long for `FileAck{saved}` or a `fileCancel` (checksum, storage) –
 * TransferFiles.SaveTimeout. No answer counts as sent: a customer's side before protocol 0.8 never confirms.
 */
export const SAVE_TIMEOUT_MS = 30 * 1000;

/**
 * An upload in progress: why it stopped (`null` while it goes on), what the customer stored, whether it confirmed the
 * stored file, who waits for that.
 */
interface Upload {
  cancelled: string | null;
  window: AdaptiveWindow;
  saved: boolean;
  wake: (() => void) | null;
}

/** What the page shows; implemented in main.ts. */
export interface FileUi {
  /** The customer offers a file; resolve true to accept. `withdrawn` aborts when the answer no longer counts (timeout, the customer withdrew the offer, reset). */
  confirm(name: string, size: number, withdrawn: AbortSignal): Promise<boolean>;
  /**
   * A received file is complete and verified. Its bytes count toward the memory budget until `release` is called – once
   * the page no longer holds the Blob.
   */
  received(name: string, data: Blob, release: () => void): void;
  /**
   * An offer was declined without asking: `too_large` – above {@link MAX_RECEIVE_SIZE}; `busy` – other files are being
   * received or asked about (too many, or too many bytes together). Without it the customer sent a file and the supporter
   * never heard of it.
   */
  refused(name: string, size: number, reason: "too_large" | "busy"): void;
  progress(name: string, done: number, total: number): void;
  failed(name: string, reason: string): void;
}

interface Incoming {
  name: string;
  size: number;
  received: number;
  parts: Uint8Array[];
  hash: Sha256;
}

/** A file to upload (the browser File API, or anything with the same surface in tests). */
export interface UploadSource {
  readonly name: string;
  readonly size: number;
  slice(start: number, end: number): { arrayBuffer(): Promise<ArrayBuffer> };
}

/**
 * Viewer side of file transfer (docs/protocol.md §5): upload to the customer, receive files offered by the customer. A
 * transfer stops when the other side cancels it (also after accepting) and when the keys are reset ({@link reset}):
 * nothing sent after that would arrive, so an upload must not report success.
 */
/** The transfer id grammar of the protocol (TransferFiles.IsValidTransferId): 1–64 ASCII letters, digits, `-`, `_`. */
export const isValidTransferId = (id: string) => /^[A-Za-z0-9_-]{1,64}$/.test(id);

export class FileTransfers {
  private readonly incoming = new Map<string, Incoming>();
  /** Offers waiting for the supporter's answer, with the signal that withdraws the question. */
  private readonly asking = new Map<string, AbortController>();
  /** Announced sizes of the offers in {@link asking}: they count toward the memory budget while asked about. */
  private readonly askingSizes = new Map<string, number>();
  /** Sizes of received files the page still holds (until it calls `release`). */
  private readonly held = new Map<object, number>();
  private readonly decisions = new Map<string, (accepted: boolean, reason?: string) => void>();
  /** Uploads in progress; a reason once cancelled. */
  private readonly uploads = new Map<string, Upload>();
  /** Counts {@link reset}s: an offer answered after a reset belongs to keys that no longer exist. */
  private generation = 0;

  /** `maxBytes`: the memory budget, {@link MAX_RECEIVE_SIZE} (smaller only in tests). */
  constructor(
    private readonly send: (payload: SessionPayload) => Promise<void>,
    private readonly ui: FileUi,
    private readonly maxBytes = MAX_RECEIVE_SIZE,
  ) {}

  async handle(payload: SessionPayload): Promise<void> {
    switch (payload.body.case) {
      case "fileOffer":
        await this.onOffer(payload.body.value);
        break;
      case "fileChunk":
        await this.onChunk(payload.body.value);
        break;
      case "fileComplete": {
        const transfer = this.incoming.get(payload.body.value.transferId);
        if (!transfer) {
          return;
        }
        this.incoming.delete(payload.body.value.transferId);
        const digest = transfer.hash.digest();
        if (transfer.received !== transfer.size || !equal(digest, payload.body.value.sha256)) {
          this.ui.failed(transfer.name, "checksum");
          // Without a word the customer's side would report the file as sent.
          await this.send(create(SessionPayloadSchema, { body: { case: "fileCancel", value: { transferId: payload.body.value.transferId, reason: "checksum" } } }));
          return;
        }
        const key = {};
        this.held.set(key, transfer.size);
        this.ui.received(transfer.name, new Blob(transfer.parts as BlobPart[], { type: "application/octet-stream" }), () => this.held.delete(key));
        // Tells the customer's side that the file arrived intact – sent alone is not received.
        await this.send(create(SessionPayloadSchema, {
          body: { case: "fileAck", value: { transferId: payload.body.value.transferId, received: BigInt(transfer.size), saved: true } },
        }));
        break;
      }
      case "fileAck": {
        const upload = this.uploads.get(payload.body.value.transferId);
        if (upload) {
          upload.window.acknowledge(Number(payload.body.value.received));
          upload.saved ||= payload.body.value.saved;
          upload.wake?.();
        }
        break;
      }
      case "fileDecision":
        this.decisions.get(payload.body.value.transferId)?.(payload.body.value.accepted);
        break;
      case "fileCancel": {
        const reason = payload.body.value.reason || "cancelled";
        const question = this.asking.get(payload.body.value.transferId);
        if (question) {
          // The customer's side withdrew its offer while the supporter is still asked: a later "accept" must not count.
          this.asking.delete(payload.body.value.transferId);
          this.askingSizes.delete(payload.body.value.transferId);
          question.abort();
        }
        const transfer = this.incoming.get(payload.body.value.transferId);
        if (transfer) {
          this.incoming.delete(payload.body.value.transferId);
          this.ui.failed(transfer.name, reason);
        }
        this.decisions.get(payload.body.value.transferId)?.(false, payload.body.value.reason); // accepted, but e.g. the disk is full
        const upload = this.uploads.get(payload.body.value.transferId);
        if (upload && upload.cancelled === null) {
          upload.cancelled = reason; // the customer's side gave up after accepting (storage, checksum …)
          upload.wake?.();
        }
        break;
      }
      default:
        break;
    }
  }

  /**
   * The keys were reset (the agent reconnected) or the connection closed: every transfer in progress is lost – files
   * being received are dropped (and reported), open questions count as declined, uploads stop.
   */
  reset(reason = "connection"): void {
    this.generation++;
    for (const question of this.asking.values()) {
      question.abort(); // questions on screen belong to the old keys: withdrawn, and no longer take a place
    }
    this.asking.clear();
    this.askingSizes.clear();
    for (const [transferId, transfer] of this.incoming) {
      this.incoming.delete(transferId);
      this.ui.failed(transfer.name, reason);
    }
    for (const decide of this.decisions.values()) {
      decide(false);
    }
    for (const upload of this.uploads.values()) {
      upload.cancelled ??= reason;
      upload.wake?.();
    }
  }

  /** Offers a file to the customer; the customer must accept it. Returns false if declined or failed. */
  async upload(file: UploadSource): Promise<boolean> {
    const transferId = crypto.randomUUID().replaceAll("-", "");
    let refusal = "";
    const decision = new Promise<boolean>((resolve) => {
      const timer = setTimeout(() => resolve(false), DECISION_TIMEOUT_MS);
      this.decisions.set(transferId, (accepted, reason = "") => {
        clearTimeout(timer);
        refusal = reason;
        resolve(accepted);
      });
    });

    await this.send(create(SessionPayloadSchema, { body: { case: "fileOffer", value: { transferId, name: file.name, size: BigInt(file.size) } } }));
    const accepted = await decision;
    this.decisions.delete(transferId);
    if (!accepted) {
      if (refusal) {
        this.ui.failed(file.name, refusal);
      }
      return false;
    }

    const state: Upload = { cancelled: null, window: uploadWindow(), saved: false, wake: null };
    this.uploads.set(transferId, state);
    try {
      const hash = new Sha256();
      for (let offset = 0; offset < file.size; ) {
        const end = offset + (await waitForChunk(state, file.size - offset)); // flow control: the relay disconnects a peer it cannot deliver to
        if (state.cancelled !== null) {
          this.ui.failed(file.name, state.cancelled);
          if (state.cancelled === "timeout") {
            // The customer is still there but stopped acknowledging: tell it, so it drops the partial file.
            await this.send(create(SessionPayloadSchema, { body: { case: "fileCancel", value: { transferId, reason: "timeout" } } }));
          }
          return false;
        }
        let data: Uint8Array;
        try {
          data = new Uint8Array(await file.slice(offset, end).arrayBuffer());
        } catch {
          // The file changed or vanished on disk after it was chosen (NotReadableError): without a word the upload
          // promise rejected, the supporter saw nothing and the customer's side waited for the rest.
          this.ui.failed(file.name, "io");
          await this.send(create(SessionPayloadSchema, { body: { case: "fileCancel", value: { transferId, reason: "io" } } }));
          return false;
        }
        hash.update(data);
        state.window.sending(data.length);
        await this.send(create(SessionPayloadSchema, { body: { case: "fileChunk", value: { transferId, offset: BigInt(offset), data } } }));
        offset = end;
        this.ui.progress(file.name, offset, file.size);
      }
      if (state.cancelled !== null) {
        this.ui.failed(file.name, state.cancelled);
        return false;
      }
      await this.send(create(SessionPayloadSchema, { body: { case: "fileComplete", value: { transferId, sha256: hash.digest() } } }));
      // Sent is not saved: the customer's side may still fail the checksum or have nowhere to put the file. A reset
      // meanwhile means the completion may have been dropped with the old keys.
      await waitForSaved(state);
      if (state.cancelled !== null) {
        this.ui.failed(file.name, state.cancelled);
        return false;
      }
      return true;
    } finally {
      this.uploads.delete(transferId);
    }
  }

  private async onOffer(offer: FileOffer): Promise<void> {
    const size = Number(offer.size);
    const name = safeName(offer.name);
    const wellFormed = isValidTransferId(offer.transferId) && !this.incoming.has(offer.transferId) && !this.asking.has(offer.transferId);
    const refusal = !wellFormed ? null
      : size > this.maxBytes ? "too_large"
      : this.incoming.size + this.asking.size >= MAX_CONCURRENT_INCOMING || this.reservedBytes() + size > this.maxBytes ? "busy"
      : null;
    if (refusal !== null) {
      this.ui.refused(name, size, refusal);
    }
    const acceptable = wellFormed && refusal === null;
    const generation = this.generation;
    let accepted = false;
    let withdrawn = false;
    if (acceptable) {
      const question = new AbortController();
      this.asking.set(offer.transferId, question);
      this.askingSizes.set(offer.transferId, size);
      let timer: ReturnType<typeof setTimeout> | undefined;
      try {
        // The customer's side waits a little longer and then gives up without a word: a later "accept" would wait forever.
        const answer = await Promise.race([
          this.ui.confirm(name, size, question.signal),
          new Promise<"timeout">((resolve) => (timer = setTimeout(() => resolve("timeout"), QUESTION_TIMEOUT_MS))),
          new Promise<"withdrawn">((resolve) => question.signal.addEventListener("abort", () => resolve("withdrawn"), { once: true })),
        ]);
        // Withdrawn by a FileCancel (a reset is told apart by the generation below), whatever the answer was.
        withdrawn = generation === this.generation && this.asking.get(offer.transferId) !== question;
        if (answer === "timeout" && !withdrawn) {
          question.abort();
          this.ui.failed(name, "timeout");
        }
        accepted = answer === true;
      } finally {
        clearTimeout(timer);
        if (generation === this.generation && this.asking.get(offer.transferId) === question) {
          this.asking.delete(offer.transferId);
          this.askingSizes.delete(offer.transferId);
        }
      }
    }
    if (generation !== this.generation) {
      // The keys were reset while the supporter was deciding: the agent no longer waits for this answer.
      this.ui.failed(name, "connection");
      return;
    }
    if (withdrawn) {
      this.ui.failed(name, "cancelled"); // nobody waits for the answer: no decision, no download
      return;
    }
    if (accepted) {
      this.incoming.set(offer.transferId, { name, size, received: 0, parts: [], hash: new Sha256() });
    }
    await this.send(create(SessionPayloadSchema, { body: { case: "fileDecision", value: { transferId: offer.transferId, accepted } } }));
  }

  /** Bytes the files being received, the offers being asked about and the received files still held take in memory. */
  private reservedBytes(): number {
    let total = 0;
    for (const size of this.held.values()) {
      total += size;
    }
    for (const transfer of this.incoming.values()) {
      total += transfer.size;
    }
    for (const size of this.askingSizes.values()) {
      total += size;
    }
    return total;
  }

  private async onChunk(chunk: FileChunk): Promise<void> {
    const transfer = this.incoming.get(chunk.transferId);
    if (!transfer) {
      return;
    }
    if (Number(chunk.offset) !== transfer.received || chunk.data.length > CHUNK_SIZE || transfer.received + chunk.data.length > transfer.size) {
      this.incoming.delete(chunk.transferId);
      this.ui.failed(transfer.name, "invalid_chunk");
      await this.send(create(SessionPayloadSchema, { body: { case: "fileCancel", value: { transferId: chunk.transferId, reason: "invalid_chunk" } } }));
      return;
    }
    transfer.parts.push(chunk.data);
    transfer.hash.update(chunk.data);
    transfer.received += chunk.data.length;
    this.ui.progress(transfer.name, transfer.received, transfer.size);
    // Stored: the customer's side may send more (flow control).
    await this.send(create(SessionPayloadSchema, { body: { case: "fileAck", value: { transferId: chunk.transferId, received: BigInt(transfer.received) } } }));
  }
}

/** The size of a chunk that fits the link. */
export function chunkSize(window: AdaptiveWindow, remaining: number): number {
  return Math.min(remaining, window.size < 2 * CHUNK_SIZE ? SMALL_CHUNK_SIZE : CHUNK_SIZE);
}

/** Resolves with the size of the next chunk once it may be sent, the upload stopped, or acknowledgments stopped (`timeout`). */
async function waitForChunk(state: Upload, remaining: number): Promise<number> {
  while (state.cancelled === null && !state.window.canSend(chunkSize(state.window, remaining))) {
    await new Promise<void>((resolve) => {
      const timer = setTimeout(() => {
        state.cancelled ??= "timeout";
        resolve();
      }, ACK_TIMEOUT_MS);
      state.wake = () => {
        clearTimeout(timer);
        resolve();
      };
    });
    state.wake = null;
  }
  return chunkSize(state.window, remaining);
}

/** Waits for the customer's `FileAck{saved}` or a cancel; after {@link SAVE_TIMEOUT_MS} the file counts as sent. */
async function waitForSaved(state: Upload): Promise<void> {
  let expired = false;
  const timer = setTimeout(() => {
    expired = true;
    state.wake?.();
  }, SAVE_TIMEOUT_MS);
  try {
    while (!expired && !state.saved && state.cancelled === null) {
      await new Promise<void>((resolve) => {
        state.wake = resolve;
      });
      state.wake = null;
    }
  } finally {
    clearTimeout(timer);
  }
}

/**
 * File name for the browser download: no path parts, no control or format characters (a bidirectional override would
 * show "invoice\u202Efdp.exe" as "invoiceexe.pdf"), never empty.
 */
export function safeName(name: string): string {
  const base = name.replaceAll("\\", "/").split("/").pop() ?? "";
  const cleaned = base.replace(/[\p{Cc}\p{Cf}<>:"|?*]/gu, "_").trim().replace(/[. ]+$/, "");
  return cleaned.length > 0 ? cleaned.slice(0, 200) : "file";
}

function equal(a: Uint8Array, b: Uint8Array): boolean {
  if (a.length !== b.length) {
    return false;
  }
  let diff = 0;
  for (let i = 0; i < a.length; i++) {
    diff |= a[i]! ^ b[i]!;
  }
  return diff === 0;
}

/** Failure reasons with their own text (`Viewer_FileReason_<reason>`); the same codes the agents send in FileCancel. */
export const FILE_FAILURE_REASONS: readonly string[] = ["io", "disk_full", "checksum", "invalid_chunk", "timeout", "connection", "cancelled", "busy", "no_user"];

/**
 * "File transfer failed: name – why" for the reasons the supporter can act on, just the name for any other. The reason
 * may come from the customer's side (FileCancel): it only selects a text and is never shown itself.
 */
export function fileFailureText(text: (key: string) => string | undefined, name: string, reason: string): string {
  const why = FILE_FAILURE_REASONS.includes(reason) ? text(`Viewer_FileReason_${reason}`) : undefined;
  if (why !== undefined) {
    return formatText(text("Viewer_FileFailedBecause") ?? "File transfer failed: {0} – {1}", name, why);
  }
  return formatText(text("Viewer_FileFailed") ?? "File transfer failed: {0}", name);
}
