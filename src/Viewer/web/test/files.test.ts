// SPDX-License-Identifier: AGPL-3.0-only
// Copyright (C) MK-ITSolutions and contributors

import { create } from "@bufbuild/protobuf";
import { describe, expect, it, vi } from "vitest";
import {
  ACK_TIMEOUT_MS,
  CHUNK_SIZE,
  SMALL_CHUNK_SIZE,
  DECISION_TIMEOUT_MS,
  FILE_FAILURE_REASONS,
  FileTransfers,
  type FileUi,
  MAX_CONCURRENT_INCOMING,
  MAX_RECEIVE_SIZE,
  QUESTION_TIMEOUT_MS,
  SAVE_TIMEOUT_MS,
  fileFailureText,
  safeName,
} from "../src/files";
import { type SessionPayload, SessionPayloadSchema } from "../src/gen/mkits/v0/session_pb";

const sha = async (data: Uint8Array) => new Uint8Array(await crypto.subtle.digest("SHA-256", data as BufferSource));

function setup(accept = true) {
  const sent: SessionPayload[] = [];
  const events: string[] = [];
  let blob: Blob | null = null;
  const ui: FileUi = {
    confirm: async () => accept,
    received: (name, data) => {
      events.push(`received ${name}`);
      blob = data;
    },
    progress: () => undefined,
    failed: (name, reason) => events.push(`failed ${name} ${reason}`),
    refused: (name, size, reason) => events.push(`refused ${name} ${size} ${reason}`),
  };
  const transfers = new FileTransfers(async (p) => void sent.push(p), ui);
  return { transfers, sent, events, blob: () => blob };
}

const payload = (body: Parameters<typeof create<typeof SessionPayloadSchema>>[1]) => create(SessionPayloadSchema, body);

describe("FileTransfers", () => {
  it("receives a verified file offered by the customer", async () => {
    const { transfers, sent, events, blob } = setup();
    const content = new Uint8Array(CHUNK_SIZE + 100).map((_, i) => i & 0xff);

    await transfers.handle(payload({ body: { case: "fileOffer", value: { transferId: "t1", name: "../secret/report.pdf", size: BigInt(content.length) } } }));
    expect(sent[0]?.body.case === "fileDecision" && sent[0].body.value.accepted).toBe(true);

    await transfers.handle(payload({ body: { case: "fileChunk", value: { transferId: "t1", offset: 0n, data: content.slice(0, CHUNK_SIZE) } } }));
    await transfers.handle(payload({ body: { case: "fileChunk", value: { transferId: "t1", offset: BigInt(CHUNK_SIZE), data: content.slice(CHUNK_SIZE) } } }));
    await transfers.handle(payload({ body: { case: "fileComplete", value: { transferId: "t1", sha256: await sha(content) } } }));

    expect(events).toEqual(["received report.pdf"]);
    expect(new Uint8Array(await blob()!.arrayBuffer())).toEqual(content);
    // the customer's side learns that the file arrived intact
    const saved = sent.at(-1);
    expect(saved?.body.case === "fileAck" && saved.body.value).toMatchObject({ transferId: "t1", received: BigInt(content.length), saved: true });
  });

  it("rejects wrong checksums and out-of-order chunks", async () => {
    const { transfers, sent, events } = setup();
    await transfers.handle(payload({ body: { case: "fileOffer", value: { transferId: "a", name: "a.bin", size: 4n } } }));
    await transfers.handle(payload({ body: { case: "fileChunk", value: { transferId: "a", offset: 0n, data: new Uint8Array(4) } } }));
    await transfers.handle(payload({ body: { case: "fileComplete", value: { transferId: "a", sha256: new Uint8Array(32) } } }));

    await transfers.handle(payload({ body: { case: "fileOffer", value: { transferId: "b", name: "b.bin", size: 10n } } }));
    await transfers.handle(payload({ body: { case: "fileChunk", value: { transferId: "b", offset: 5n, data: new Uint8Array(5) } } }));

    expect(events).toEqual(["failed a.bin checksum", "failed b.bin invalid_chunk"]);
    const cancels = sent.flatMap((p) => (p.body.case === "fileCancel" ? [`${p.body.value.transferId} ${p.body.value.reason}`] : []));
    expect(cancels).toEqual(["a checksum", "b invalid_chunk"]);
    expect(sent.some((p) => p.body.case === "fileAck" && p.body.value.saved)).toBe(false);
  });

  it("declines offers beyond the limit without asking, also a repeated id", async () => {
    const sent: SessionPayload[] = [];
    const questions: string[] = [];
    const answers: ((accepted: boolean) => void)[] = [];
    const signals: AbortSignal[] = [];
    const refusals: string[] = [];
    const ui: FileUi = {
      confirm: (name, _size, withdrawn) => {
        questions.push(name);
        signals.push(withdrawn);
        return new Promise<boolean>((resolve) => answers.push(resolve));
      },
      received: () => undefined,
      progress: () => undefined,
      failed: () => undefined,
      refused: (name, _size, reason) => refusals.push(`${name} ${reason}`),
    };
    const transfers = new FileTransfers(async (p) => void sent.push(p), ui);
    const offer = (id: string) => transfers.handle(payload({ body: { case: "fileOffer", value: { transferId: id, name: `${id}.bin`, size: 1n } } }));
    const declined = (id: string) => sent.some((p) => p.body.case === "fileDecision" && p.body.value.transferId === id && !p.body.value.accepted);

    const open = Array.from({ length: MAX_CONCURRENT_INCOMING }, (_, i) => offer(`o${i}`)); // still waiting for answers
    await offer("o0"); // the same id again
    await offer("flood");

    expect(questions).toEqual(Array.from({ length: MAX_CONCURRENT_INCOMING }, (_, i) => `o${i}.bin`));
    expect(declined("o0") && declined("flood")).toBe(true);
    expect(refusals).toEqual(["flood.bin busy"]); // the supporter hears of the declined file; a repeated id is ignored

    answers[0]!(false); // one question answered: room for the next offer
    await open[0];
    void offer("next");
    expect(questions.at(-1)).toBe("next.bin");

    transfers.reset(); // questions left on screen after a reconnect are withdrawn and no longer take a place
    expect(signals[1]!.aborted && signals.at(-1)!.aborted).toBe(true);
    void offer("fresh");
    expect(questions.at(-1)).toBe("fresh.bin");
  });

  it("tells the supporter about a file too large for the browser, without asking", async () => {
    const { transfers, sent, events } = setup();
    const size = MAX_RECEIVE_SIZE + 1;

    await transfers.handle(payload({ body: { case: "fileOffer", value: { transferId: "big", name: "disk.vhdx", size: BigInt(size) } } }));

    expect(events).toEqual([`refused disk.vhdx ${size} too_large`]);
    expect(sent[0]?.body.case === "fileDecision" && !sent[0].body.value.accepted).toBe(true);
  });

  it("keeps the files received at once within the memory budget", async () => {
    const { transfers, sent, events } = setup();
    const offer = (id: string, size: number) => transfers.handle(payload({ body: { case: "fileOffer", value: { transferId: id, name: `${id}.bin`, size: BigInt(size) } } }));
    const accepted = (id: string) => sent.some((p) => p.body.case === "fileDecision" && p.body.value.transferId === id && p.body.value.accepted);
    const gib = 1024 * 1024 * 1024;

    await offer("a", 1.5 * gib); // accepted, now being received
    await offer("b", 1 * gib); // would make 2.5 GiB in memory together
    await offer("c", 0.25 * gib); // fits next to the first

    expect(accepted("a") && !accepted("b") && accepted("c")).toBe(true);
    expect(events).toEqual([`refused b.bin ${gib} busy`]);

    await transfers.handle(payload({ body: { case: "fileCancel", value: { transferId: "a", reason: "cancelled" } } }));
    await offer("b2", 1 * gib); // room again once the first is gone
    expect(accepted("b2")).toBe(true);
  });

  it("ignores offers with ids outside the protocol's grammar, without telling anybody", async () => {
    const { transfers, sent, events } = setup();

    await transfers.handle(payload({ body: { case: "fileOffer", value: { transferId: "id with spaces", name: "a.bin", size: BigInt(MAX_RECEIVE_SIZE + 1) } } }));
    await transfers.handle(payload({ body: { case: "fileOffer", value: { transferId: "!", name: "b.bin", size: 1n } } }));

    expect(events).toEqual([]);
    expect(sent.every((p) => p.body.case === "fileDecision" && !p.body.value.accepted)).toBe(true);
  });

  it("counts a received file toward the budget until the page releases it", async () => {
    const sent: SessionPayload[] = [];
    const refusals: string[] = [];
    const releases: (() => void)[] = [];
    const transfers = new FileTransfers(async (p) => void sent.push(p), {
      confirm: async () => true,
      received: (_name, _data, release) => releases.push(release),
      progress: () => undefined,
      failed: () => undefined,
      refused: (name, _size, reason) => refusals.push(`${name} ${reason}`),
    }, 10);
    const accepted = (id: string) => sent.some((p) => p.body.case === "fileDecision" && p.body.value.transferId === id && p.body.value.accepted);
    const content = new Uint8Array(8).fill(7);

    await transfers.handle(payload({ body: { case: "fileOffer", value: { transferId: "r1", name: "r1.bin", size: 8n } } }));
    await transfers.handle(payload({ body: { case: "fileChunk", value: { transferId: "r1", offset: 0n, data: content } } }));
    await transfers.handle(payload({ body: { case: "fileComplete", value: { transferId: "r1", sha256: await sha(content) } } }));
    await transfers.handle(payload({ body: { case: "fileOffer", value: { transferId: "r2", name: "r2.bin", size: 8n } } }));

    expect(releases).toHaveLength(1);
    expect(accepted("r2")).toBe(false); // the first file is still held by the page
    expect(refusals).toEqual(["r2.bin busy"]);

    releases[0]!();
    await transfers.handle(payload({ body: { case: "fileOffer", value: { transferId: "r3", name: "r3.bin", size: 8n } } }));
    expect(accepted("r3")).toBe(true);
  });

  it("declines an offer the supporter leaves unanswered, as the customer's side gives up", async () => {
    vi.useFakeTimers();
    try {
      const sent: SessionPayload[] = [];
      const events: string[] = [];
      const ui: FileUi = {
        confirm: () => new Promise<boolean>(() => undefined), // never answered
        received: () => undefined,
        progress: () => undefined,
        failed: (name, reason) => events.push(`failed ${name} ${reason}`),
        refused: () => undefined,
      };
      const transfers = new FileTransfers(async (p) => void sent.push(p), ui);

      const offered = transfers.handle(payload({ body: { case: "fileOffer", value: { transferId: "t", name: "x.bin", size: 1n } } }));
      await vi.advanceTimersByTimeAsync(QUESTION_TIMEOUT_MS);
      await offered;

      // Before the customer's side gives up, so a last-moment answer would still have reached it.
      expect(QUESTION_TIMEOUT_MS).toBeLessThan(DECISION_TIMEOUT_MS);
      expect(events).toEqual(["failed x.bin timeout"]);
      expect(sent[0]?.body.case === "fileDecision" && sent[0].body.value.accepted).toBe(false);
    } finally {
      vi.useRealTimers();
    }
  });

  it("withdraws the question when the customer's side cancels its offer", async () => {
    const sent: SessionPayload[] = [];
    const events: string[] = [];
    let answer: (accepted: boolean) => void = () => undefined;
    let signal: AbortSignal | undefined;
    const ui: FileUi = {
      confirm: (_name, _size, withdrawn) => {
        signal = withdrawn;
        return new Promise<boolean>((resolve) => (answer = resolve));
      },
      received: () => undefined,
      progress: () => undefined,
      failed: (name, reason) => events.push(`failed ${name} ${reason}`),
      refused: () => undefined,
    };
    const transfers = new FileTransfers(async (p) => void sent.push(p), ui);

    const offered = transfers.handle(payload({ body: { case: "fileOffer", value: { transferId: "w", name: "x.bin", size: 1n } } }));
    await transfers.handle(payload({ body: { case: "fileCancel", value: { transferId: "w", reason: "cancelled" } } }));
    answer(true); // a late "accept" does not count
    await offered;

    expect(signal?.aborted).toBe(true);
    expect(events).toEqual(["failed x.bin cancelled"]);
    expect(sent).toHaveLength(0);

    // The place is free again.
    const next = transfers.handle(payload({ body: { case: "fileOffer", value: { transferId: "w2", name: "y.bin", size: 1n } } }));
    answer(true);
    await next;
    expect(sent[0]?.body.case === "fileDecision" && sent[0].body.value.accepted).toBe(true);
  });

  it("declines without storing when the supporter says no", async () => {
    const { transfers, sent } = setup(false);
    await transfers.handle(payload({ body: { case: "fileOffer", value: { transferId: "t", name: "x", size: 1n } } }));
    await transfers.handle(payload({ body: { case: "fileChunk", value: { transferId: "t", offset: 0n, data: new Uint8Array(1) } } }));

    expect(sent).toHaveLength(1);
    expect(sent[0]?.body.case === "fileDecision" && sent[0].body.value.accepted).toBe(false);
  });

  it("uploads in chunks after the customer accepted, with checksum", async () => {
    const { transfers, sent } = setup();
    const content = new Uint8Array(SMALL_CHUNK_SIZE * 2 + 1).map((_, i) => (i * 7) & 0xff);
    const file = { name: "tool.zip", size: content.length, slice: (s: number, e: number) => ({ arrayBuffer: async () => content.slice(s, e).buffer }) };

    const upload = transfers.upload(file);
    await new Promise((r) => setTimeout(r, 0));
    const offer = sent[0];
    expect(offer?.body.case).toBe("fileOffer");
    const transferId = offer?.body.case === "fileOffer" ? offer.body.value.transferId : "";
    await transfers.handle(payload({ body: { case: "fileDecision", value: { transferId, accepted: true } } }));
    await vi.waitFor(() => expect(sent.at(-1)?.body.case).toBe("fileComplete"));
    await transfers.handle(payload({ body: { case: "fileAck", value: { transferId, received: BigInt(content.length), saved: true } } }));

    expect(await upload).toBe(true);
    const chunks = sent.filter((p) => p.body.case === "fileChunk");
    expect(chunks).toHaveLength(3);
    const complete = sent.at(-1);
    expect(complete?.body.case === "fileComplete" && complete.body.value.sha256).toEqual(await sha(content));
  });

  it("stops an accepted upload when the customer cancels it", async () => {
    const sent: SessionPayload[] = [];
    const events: string[] = [];
    let transfers: FileTransfers;
    // the customer's side gives up (e.g. disk full) as soon as the first chunk arrives
    const send = async (p: SessionPayload) => {
      sent.push(p);
      if (p.body.case === "fileChunk" && p.body.value.offset === 0n) {
        await transfers.handle(payload({ body: { case: "fileCancel", value: { transferId: p.body.value.transferId, reason: "io" } } }));
      }
    };
    transfers = new FileTransfers(send, { confirm: async () => true, received: () => undefined, progress: () => undefined, refused: () => undefined, failed: (n, r) => events.push(`failed ${n} ${r}`) });
    const content = new Uint8Array(CHUNK_SIZE * 3);
    const file = { name: "big.iso", size: content.length, slice: (s: number, e: number) => ({ arrayBuffer: async () => content.slice(s, e).buffer }) };

    const upload = transfers.upload(file);
    await new Promise((r) => setTimeout(r, 0));
    const transferId = sent[0]?.body.case === "fileOffer" ? sent[0].body.value.transferId : "";
    await transfers.handle(payload({ body: { case: "fileDecision", value: { transferId, accepted: true } } }));

    expect(await upload).toBe(false);
    expect(sent.filter((p) => p.body.case === "fileChunk")).toHaveLength(1);
    expect(sent.some((p) => p.body.case === "fileComplete")).toBe(false);
    expect(events).toEqual(["failed big.iso io"]);
  });

  it("fails an upload reset while its completion is sent", async () => {
    const sent: SessionPayload[] = [];
    const events: string[] = [];
    let transfers: FileTransfers;
    const send = async (p: SessionPayload) => {
      sent.push(p);
      if (p.body.case === "fileComplete") {
        transfers.reset(); // the agent reconnected meanwhile: the frame went nowhere
      }
    };
    transfers = new FileTransfers(send, { confirm: async () => true, received: () => undefined, progress: () => undefined, refused: () => undefined, failed: (n, r) => events.push(`failed ${n} ${r}`) });
    const upload = transfers.upload({ name: "a.bin", size: 1, slice: () => ({ arrayBuffer: async () => new ArrayBuffer(1) }) });
    await new Promise((r) => setTimeout(r, 0));
    const transferId = sent[0]?.body.case === "fileOffer" ? sent[0].body.value.transferId : "";
    await transfers.handle(payload({ body: { case: "fileDecision", value: { transferId, accepted: true } } }));

    expect(await upload).toBe(false);
    expect(events).toEqual(["failed a.bin connection"]);
  });

  it("reset fails transfers in progress and declines open questions", async () => {
    const { transfers, sent, events } = setup();
    await transfers.handle(payload({ body: { case: "fileOffer", value: { transferId: "in", name: "log.txt", size: 10n } } }));
    await transfers.handle(payload({ body: { case: "fileChunk", value: { transferId: "in", offset: 0n, data: new Uint8Array(5) } } }));
    const pending = transfers.upload({ name: "x.bin", size: 1, slice: () => ({ arrayBuffer: async () => new ArrayBuffer(1) }) });
    await new Promise((r) => setTimeout(r, 0));

    transfers.reset();

    expect(await pending).toBe(false);
    expect(events).toEqual(["failed log.txt connection"]);
    // a late chunk or completion for the dropped transfer is ignored
    await transfers.handle(payload({ body: { case: "fileComplete", value: { transferId: "in", sha256: new Uint8Array(32) } } }));
    expect(events).toHaveLength(1);
    expect(sent.some((p) => p.body.case === "fileChunk")).toBe(false);
  });

  it("does not answer an offer decided after a reset", async () => {
    const sent: SessionPayload[] = [];
    const events: string[] = [];
    let decide: (accepted: boolean) => void = () => undefined;
    const transfers = new FileTransfers(async (p) => void sent.push(p), {
      confirm: () => new Promise<boolean>((resolve) => (decide = resolve)),
      received: () => undefined,
      progress: () => undefined,
      failed: (n, r) => events.push(`failed ${n} ${r}`),
      refused: () => undefined,
    });

    const offer = transfers.handle(payload({ body: { case: "fileOffer", value: { transferId: "t", name: "a.txt", size: 1n } } }));
    await new Promise((r) => setTimeout(r, 0));
    transfers.reset();
    decide(true);
    await offer;

    expect(sent).toHaveLength(0);
    expect(events).toEqual(["failed a.txt connection"]);
    await transfers.handle(payload({ body: { case: "fileChunk", value: { transferId: "t", offset: 0n, data: new Uint8Array(1) } } }));
    expect(events).toHaveLength(1);
  });

  it("acknowledges stored chunks", async () => {
    const { transfers, sent } = setup();
    await transfers.handle(payload({ body: { case: "fileOffer", value: { transferId: "t", name: "a.bin", size: 10n } } }));
    await transfers.handle(payload({ body: { case: "fileChunk", value: { transferId: "t", offset: 0n, data: new Uint8Array(4) } } }));
    await transfers.handle(payload({ body: { case: "fileChunk", value: { transferId: "t", offset: 4n, data: new Uint8Array(6) } } }));

    const acks = sent.flatMap((p) => (p.body.case === "fileAck" ? [p.body.value.received] : []));
    expect(acks).toEqual([4n, 10n]);
  });

  it("keeps at most the window unacknowledged", async () => {
    const { transfers, sent } = setup();
    const windowChunks = 4; // at the start; later it follows the link (AdaptiveWindow)
    const content = new Uint8Array((windowChunks + 2) * SMALL_CHUNK_SIZE);
    const file = { name: "big.bin", size: content.length, slice: (s: number, e: number) => ({ arrayBuffer: async () => content.slice(s, e).buffer }) };
    const chunks = () => sent.filter((p) => p.body.case === "fileChunk").length;
    const ack = (received: number) => transfers.handle(payload({ body: { case: "fileAck", value: { transferId, received: BigInt(received) } } }));

    const upload = transfers.upload(file);
    await new Promise((r) => setTimeout(r, 0));
    const transferId = sent[0]?.body.case === "fileOffer" ? sent[0].body.value.transferId : "";
    await transfers.handle(payload({ body: { case: "fileDecision", value: { transferId, accepted: true } } }));
    await new Promise((r) => setTimeout(r, 50));
    expect(chunks()).toBe(windowChunks); // the window is full: waits for the customer

    await ack(SMALL_CHUNK_SIZE); // one chunk stored: one more may go
    await new Promise((r) => setTimeout(r, 50));
    expect(chunks()).toBe(windowChunks + 1);

    await ack(content.length);
    await vi.waitFor(() => expect(sent.at(-1)?.body.case).toBe("fileComplete"));
    await transfers.handle(payload({ body: { case: "fileAck", value: { transferId, received: BigInt(content.length), saved: true } } }));
    expect(await upload).toBe(true);
    expect(chunks()).toBe(windowChunks + 2);
  });

  it("fails an upload whose file can no longer be read, and tells the customer's side", async () => {
    const { transfers, sent, events } = setup();
    const unreadable = {
      name: "report.xlsx",
      size: 10,
      slice: () => ({
        arrayBuffer: async (): Promise<ArrayBuffer> => {
          throw new DOMException("changed on disk", "NotReadableError");
        },
      }),
    };
    const upload = transfers.upload(unreadable);
    await new Promise((r) => setTimeout(r, 0));
    const transferId = sent[0]?.body.case === "fileOffer" ? sent[0].body.value.transferId : "";
    await transfers.handle(payload({ body: { case: "fileDecision", value: { transferId, accepted: true } } }));

    expect(await upload).toBe(false);
    expect(events).toEqual(["failed report.xlsx io"]);
    const cancel = sent.at(-1);
    expect(cancel?.body.case === "fileCancel" && cancel.body.value).toMatchObject({ transferId, reason: "io" });
  });

  it("fails an upload the customer's side could not save", async () => {
    const { transfers, sent, events } = setup();
    const upload = transfers.upload({ name: "setup.exe", size: 1, slice: () => ({ arrayBuffer: async () => new ArrayBuffer(1) }) });
    await new Promise((r) => setTimeout(r, 0));
    const transferId = sent[0]?.body.case === "fileOffer" ? sent[0].body.value.transferId : "";
    await transfers.handle(payload({ body: { case: "fileDecision", value: { transferId, accepted: true } } }));
    await vi.waitFor(() => expect(sent.at(-1)?.body.case).toBe("fileComplete"));

    // sent completely, but the disk filled up on the last write
    await transfers.handle(payload({ body: { case: "fileCancel", value: { transferId, reason: "io" } } }));

    expect(await upload).toBe(false);
    expect(events).toEqual(["failed setup.exe io"]);
  });

  it("says why a file the customer accepted cannot be stored there", async () => {
    const { transfers, sent, events } = setup();
    const upload = transfers.upload({ name: "image.iso", size: 1, slice: () => ({ arrayBuffer: async () => new ArrayBuffer(1) }) });
    await new Promise((r) => setTimeout(r, 0));
    const transferId = sent[0]?.body.case === "fileOffer" ? sent[0].body.value.transferId : "";

    await transfers.handle(payload({ body: { case: "fileCancel", value: { transferId, reason: "disk_full" } } })); // instead of a decision

    expect(await upload).toBe(false);
    expect(events).toEqual(["failed image.iso disk_full"]);
    expect(sent).toHaveLength(1);
  });

  it("counts an upload as sent when the customer's side never confirms (before protocol 0.8)", async () => {
    vi.useFakeTimers();
    try {
      const { transfers, sent, events } = setup();
      let done: boolean | null = null;
      void transfers.upload({ name: "a.txt", size: 1, slice: () => ({ arrayBuffer: async () => new ArrayBuffer(1) }) }).then((r) => (done = r));
      await vi.advanceTimersByTimeAsync(0);
      const transferId = sent[0]?.body.case === "fileOffer" ? sent[0].body.value.transferId : "";
      await transfers.handle(payload({ body: { case: "fileDecision", value: { transferId, accepted: true } } }));
      await transfers.handle(payload({ body: { case: "fileAck", value: { transferId, received: 1n } } })); // a plain acknowledgment
      await vi.advanceTimersByTimeAsync(SAVE_TIMEOUT_MS - 1);
      expect(done).toBeNull();

      await vi.advanceTimersByTimeAsync(1);
      expect(done).toBe(true);
      expect(events).toEqual([]);
    } finally {
      vi.useRealTimers();
    }
  });

  it("gives up when the customer stops acknowledging", async () => {
    vi.useFakeTimers();
    try {
      const { transfers, sent, events } = setup();
      const content = new Uint8Array(5 * CHUNK_SIZE);
      const file = { name: "big.bin", size: content.length, slice: (s: number, e: number) => ({ arrayBuffer: async () => content.slice(s, e).buffer }) };

      const upload = transfers.upload(file);
      await vi.advanceTimersByTimeAsync(0);
      const transferId = sent[0]?.body.case === "fileOffer" ? sent[0].body.value.transferId : "";
      await transfers.handle(payload({ body: { case: "fileDecision", value: { transferId, accepted: true } } }));
      await vi.advanceTimersByTimeAsync(ACK_TIMEOUT_MS);

      expect(await upload).toBe(false);
      expect(events).toEqual(["failed big.bin timeout"]);
      expect(sent.at(-1)?.body.case).toBe("fileCancel");
    } finally {
      vi.useRealTimers();
    }
  });

  it("sanitizes names for downloads", () => {
    expect(safeName("C:\\Users\\x\\evil.exe")).toBe("evil.exe");
    expect(safeName("a<b>.txt")).toBe("a_b_.txt");
    expect(safeName("...")).toBe("file");
    expect(safeName("invoice\u202Efdp.exe")).toBe("invoice_fdp.exe");
    expect(safeName("a\u0085b")).toBe("a_b");
    expect(safeName("a\u{E0001}b.txt")).toBe("a_b.txt"); // outside the BMP
  });
});

describe("fileFailureText", () => {
  const texts: Record<string, string> = {
    Viewer_FileFailed: "Failed: {0}",
    Viewer_FileFailedBecause: "Failed: {0} – {1}",
    Viewer_FileReason_io: "disk full?",
  };
  const text = (key: string): string | undefined => texts[key];

  it("names the reason the supporter can act on", () => {
    expect(fileFailureText(text, "a.txt", "io")).toBe("Failed: a.txt – disk full?");
  });

  it("never shows a reason it has no text for, even one sent by the other side", () => {
    expect(fileFailureText(text, "a.txt", "Call +1 555 0100 to unlock")).toBe("Failed: a.txt");
    expect(fileFailureText(text, "a.txt", "constructor")).toBe("Failed: a.txt");
    expect(fileFailureText(text, "a.txt", "checksum")).toBe("Failed: a.txt"); // known code, but no text loaded
  });

  it("keeps placeholders and dollar patterns in the file name as they are", () => {
    expect(fileFailureText(text, "{1} $& x.txt", "io")).toBe("Failed: {1} $& x.txt – disk full?");
  });

  it("covers every reason the agents send", () => {
    expect([...FILE_FAILURE_REASONS].sort()).toEqual(["busy", "cancelled", "checksum", "connection", "disk_full", "invalid_chunk", "io", "no_user", "timeout"]);
  });
});
