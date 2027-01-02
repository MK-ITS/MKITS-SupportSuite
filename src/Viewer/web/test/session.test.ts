// SPDX-License-Identifier: AGPL-3.0-only
// Copyright (C) MK-ITSolutions and contributors

import { create, fromBinary, toBinary } from "@bufbuild/protobuf";
import { describe, expect, it, vi } from "vitest";
import { concat } from "../src/crypto";
import { type Frame, FrameSchema, PeerRole, SessionStatus } from "../src/gen/mkits/v0/frame_pb";
import { Channel, SessionPayloadSchema } from "../src/gen/mkits/v0/session_pb";
import { ASK_AFTER_MS, ASK_TIMEOUT_MS, channelFor, CONNECT_TIMEOUT_MS, IDLE_TIMEOUT_MS, MAX_PAYLOAD_SIZE, payloadFits, PROBE_TIMEOUT_MS, type SocketLike, ViewerSession } from "../src/session";

const { subtle } = globalThis.crypto;
const enc = new TextEncoder();
const SESSION_ID = "0192f0c4-1c2d-7a3b-8000-000000000042";

class FakeSocket implements SocketLike {
  binaryType = "";
  readyState = 0;
  onopen: ((ev: unknown) => void) | null = null;
  onmessage: ((ev: { data: unknown }) => void) | null = null;
  onclose: ((ev: unknown) => void) | null = null;
  readonly sent: Frame[] = [];
  send(data: Uint8Array): void {
    this.sent.push(fromBinary(FrameSchema, data));
  }
  close(): void {
    this.onclose?.({});
  }
  open(): void {
    this.readyState = 1;
    this.onopen?.({});
  }
  deliver(frame: Parameters<typeof create<typeof FrameSchema>>[1]): void {
    const bytes = toBinary(FrameSchema, create(FrameSchema, frame));
    this.onmessage?.({ data: bytes.buffer.slice(bytes.byteOffset, bytes.byteOffset + bytes.byteLength) });
  }
}

const flush = () => new Promise((r) => setTimeout(r, 20));

/** Waits until the condition holds – WebCrypto key generation can take a while on slow CI runners. */
async function until(condition: () => boolean, timeoutMs = 5000): Promise<void> {
  const deadline = Date.now() + timeoutMs;
  while (!condition() && Date.now() < deadline) {
    await flush();
  }
}

/** The agent side of the key agreement, implemented independently with WebCrypto. */
async function agentKeys(viewerSpki: Uint8Array) {
  const pair = await subtle.generateKey({ name: "ECDH", namedCurve: "P-256" }, true, ["deriveBits"]);
  const spki = new Uint8Array(await subtle.exportKey("spki", pair.publicKey));
  const viewerKey = await subtle.importKey("spki", viewerSpki as BufferSource, { name: "ECDH", namedCurve: "P-256" }, false, []);
  const shared = await subtle.deriveBits({ name: "ECDH", public: viewerKey }, pair.privateKey, 256);
  const hk = await subtle.importKey("raw", shared, "HKDF", false, ["deriveBits"]);
  const keys = new Uint8Array(await subtle.deriveBits({ name: "HKDF", hash: "SHA-256", salt: enc.encode(SESSION_ID), info: concat(enc.encode("mkits/v0/e2e"), spki, viewerSpki) as BufferSource }, hk, 512));
  return { spki, send: await subtle.importKey("raw", keys.slice(0, 32), "AES-GCM", false, ["encrypt"]), receive: await subtle.importKey("raw", keys.slice(32), "AES-GCM", false, ["decrypt"]) };
}

function nonceAndAad(channel: number, sequence: bigint) {
  const iv = new Uint8Array(12);
  new DataView(iv.buffer).setUint32(0, channel);
  new DataView(iv.buffer).setBigUint64(4, sequence);
  const sid = enc.encode(SESSION_ID);
  const aad = new Uint8Array(sid.length + 12);
  aad.set(sid);
  new DataView(aad.buffer).setUint32(sid.length, channel);
  new DataView(aad.buffer).setBigUint64(sid.length + 4, sequence);
  return { iv, additionalData: aad };
}

describe("ViewerSession", () => {
  it("handshake, key exchange on ACTIVE, encrypted payloads both ways", async () => {
    const socket = new FakeSocket();
    const received: string[] = [];
    let securityCode = "";
    let keysReset = 0;
    const session = new ViewerSession(
      {
        payload: (p) => received.push(p.body.case === "chatMessage" ? p.body.value.text : String(p.body.case)),
        securityCode: (c) => (securityCode = c),
        keysReset: () => keysReset++,
      },
      () => socket);

    session.connect("wss://example.test/ws/viewer", "ticket-123", SESSION_ID);
    socket.open();
    expect(socket.sent[0]?.body.case).toBe("hello");
    expect(socket.sent[0]?.body.case === "hello" && socket.sent[0].body.value.role).toBe(PeerRole.VIEWER);

    socket.deliver({ body: { case: "helloAck", value: { heartbeatSeconds: 30 } } });
    await until(() => socket.sent.length > 1);
    const auth = socket.sent[1];
    expect(auth?.body.case === "authenticate" && auth.body.value.method.case === "viewerTicket" && auth.body.value.method.value.ticket).toBe("ticket-123");

    socket.deliver({ body: { case: "sessionState", value: { sessionId: SESSION_ID, status: SessionStatus.ACTIVE } } });
    await until(() => socket.sent.length > 2);
    const exchange = socket.sent[2];
    expect(exchange?.body.case).toBe("keyExchange");
    const viewerSpki = exchange?.body.case === "keyExchange" ? exchange.body.value.ephemeralPublicKey : new Uint8Array();

    const agent = await agentKeys(viewerSpki);
    socket.deliver({ body: { case: "keyExchange", value: { sessionId: SESSION_ID, ephemeralPublicKey: agent.spki } } });
    await until(() => session.ready);
    expect(session.ready).toBe(true);
    await until(() => securityCode !== ""); // computed right after the keys, with one more await
    expect(securityCode).toMatch(/^\d{3} \d{3}$/);

    // agent → viewer
    const chat = toBinary(SessionPayloadSchema, create(SessionPayloadSchema, { body: { case: "chatMessage", value: { text: "hi supporter" } } }));
    const ciphertext = new Uint8Array(await subtle.encrypt({ name: "AES-GCM", ...nonceAndAad(Channel.CHAT, 1n) }, agent.send, chat));
    socket.deliver({ body: { case: "sessionData", value: { sessionId: SESSION_ID, channel: Channel.CHAT, sequence: 1n, ciphertext } } });
    // replay is dropped
    socket.deliver({ body: { case: "sessionData", value: { sessionId: SESSION_ID, channel: Channel.CHAT, sequence: 1n, ciphertext } } });
    await until(() => received.length > 0);
    await flush(); // give a (wrongly accepted) replay the chance to arrive
    expect(received).toEqual(["hi supporter"]);

    // viewer → agent; a payload above one relay message is not sent (the relay would close the connection)
    const huge = create(SessionPayloadSchema, { body: { case: "clipboardText", value: { text: "x".repeat(MAX_PAYLOAD_SIZE) } } });
    expect(payloadFits(huge)).toBe(false);
    const sentBefore = socket.sent.length;
    await session.send(huge);
    expect(socket.sent.length).toBe(sentBefore);
    await session.send(create(SessionPayloadSchema, { body: { case: "chatMessage", value: { text: "hello customer" } } }));
    const data = socket.sent.at(-1);
    expect(data?.body.case).toBe("sessionData");
    if (data?.body.case === "sessionData") {
      const plaintext = await subtle.decrypt({ name: "AES-GCM", ...nonceAndAad(data.body.value.channel, data.body.value.sequence) }, agent.receive, data.body.value.ciphertext as BufferSource);
      const payload = fromBinary(SessionPayloadSchema, new Uint8Array(plaintext));
      expect(payload.body.case === "chatMessage" && payload.body.value.text).toBe("hello customer");
    }
    expect(keysReset).toBe(0);

    // the agent reconnected: the keys are dropped (reported once) and a fresh key exchange starts
    const before = socket.sent.length;
    socket.deliver({ body: { case: "sessionState", value: { sessionId: SESSION_ID, status: SessionStatus.ACTIVE } } });
    await until(() => socket.sent.length > before);
    expect(socket.sent.at(-1)?.body.case).toBe("keyExchange");
    expect(session.ready).toBe(false);
    expect(keysReset).toBe(1);
  });

  it("permanent device: accepts only a key exchange signed with the device key", async () => {
    const deviceKey = await subtle.generateKey({ name: "ECDSA", namedCurve: "P-256" }, false, ["sign", "verify"]);
    const deviceSpki = new Uint8Array(await subtle.exportKey("spki", deviceKey.publicKey));
    const forger = await subtle.generateKey({ name: "ECDSA", namedCurve: "P-256" }, false, ["sign", "verify"]);

    for (const signer of [forger, deviceKey]) {
      const socket = new FakeSocket();
      const errors: string[] = [];
      const session = new ViewerSession({ error: (c) => errors.push(c) }, () => socket);
      session.connect("wss://example.test/ws/viewer", "t", SESSION_ID, deviceSpki);
      socket.open();
      socket.deliver({ body: { case: "helloAck", value: { heartbeatSeconds: 30 } } });
      socket.deliver({ body: { case: "sessionState", value: { sessionId: SESSION_ID, status: SessionStatus.ACTIVE } } });
      await until(() => socket.sent.some((f) => f.body.case === "keyExchange"));
      const exchange = socket.sent.find((f) => f.body.case === "keyExchange");
      const viewerSpki = exchange?.body.case === "keyExchange" ? exchange.body.value.ephemeralPublicKey : new Uint8Array();

      const agent = await agentKeys(viewerSpki);
      const signature = new Uint8Array(await subtle.sign({ name: "ECDSA", hash: "SHA-256" }, signer.privateKey, agent.spki as BufferSource));
      socket.deliver({ body: { case: "keyExchange", value: { sessionId: SESSION_ID, ephemeralPublicKey: agent.spki, deviceSignature: signature } } });

      if (signer === forger) {
        await until(() => errors.length > 0);
        expect(errors).toEqual(["DEVICE_SIGNATURE_INVALID"]);
        expect(session.ready).toBe(false);
      } else {
        await until(() => session.ready);
        expect(session.ready).toBe(true);
        expect(errors).toEqual([]);
      }
    }
  });

  it("answers pings and reports errors", async () => {
    const socket = new FakeSocket();
    const errors: string[] = [];
    const session = new ViewerSession({ error: (c) => errors.push(c) }, () => socket);
    session.connect("wss://example.test/ws/viewer", "t", SESSION_ID);
    socket.open();

    socket.deliver({ body: { case: "ping", value: { timestampMs: 5n } } });
    socket.deliver({ body: { case: "error", value: { code: "CONSENT_DENIED" } } });
    await flush();

    expect(socket.sent.some((f) => f.body.case === "pong")).toBe(true);
    expect(errors).toEqual(["CONSENT_DENIED"]);
  });

  it("hands over what arrived before the close, then reports the close", async () => {
    // The server says why and closes at once. While earlier frames were still being handled, the close overtook the
    // reason: the page reconnected although it was refused, and the customer was asked again.
    const socket = new FakeSocket();
    const events: string[] = [];
    const session = new ViewerSession({ error: (code) => events.push(code), closed: () => events.push("closed") }, () => socket);
    session.connect("wss://example.test/ws/viewer", "ticket", SESSION_ID);
    socket.open();

    socket.deliver({ body: { case: "sessionState", value: { sessionId: SESSION_ID, status: SessionStatus.ACTIVE } } }); // makes keys: takes a moment
    socket.deliver({ body: { case: "error", value: { code: "CONSENT_DENIED" } } });
    socket.close();

    await until(() => events.length > 1);
    expect(events).toEqual(["CONSENT_DENIED", "closed"]);
  });

  it("ends the session after the reconnect when the connection was lost", async () => {
    const sockets = [new FakeSocket(), new FakeSocket()];
    let opened = 0;
    let closed = 0;
    const session = new ViewerSession({ closed: () => closed++ }, () => sockets[opened++]!);
    session.connect("wss://example.test/ws/viewer", "t1", SESSION_ID);
    sockets[0]!.open();
    sockets[0]!.close();
    await until(() => closed > 0);

    session.end(); // "End session" while reconnecting
    session.connect("wss://example.test/ws/viewer", "t2", SESSION_ID);
    sockets[1]!.open();
    sockets[1]!.deliver({ body: { case: "authResult", value: { ok: true, peerId: "v2" } } });

    await until(() => sockets[1]!.sent.length > 1);
    expect(sockets[1]!.sent.map((f) => f.body.case)).toEqual(["hello", "endSession"]);
  });

  it("gives up a new connection that does not confirm the end either", async () => {
    vi.useFakeTimers();
    try {
      const socket = new FakeSocket();
      let closed = 0;
      const session = new ViewerSession({ closed: () => closed++ }, () => socket);
      session.end(); // not connected yet
      session.connect("wss://example.test/ws/viewer", "t2", SESSION_ID);
      socket.open();
      socket.deliver({ body: { case: "authResult", value: { ok: true, peerId: "v2" } } });
      await vi.advanceTimersByTimeAsync(PROBE_TIMEOUT_MS - 1);
      expect(closed).toBe(0);

      await vi.advanceTimersByTimeAsync(1);
      expect(closed).toBe(1);
    } finally {
      vi.useRealTimers();
    }
  });

  it("gives up a dead connection when it is asked to answer", async () => {
    vi.useFakeTimers();
    try {
      for (const ask of [(s: ViewerSession) => s.probe(), (s: ViewerSession) => s.end()]) {
        for (const answers of [true, false]) {
          const socket = new FakeSocket();
          let closed = 0;
          const session = new ViewerSession({ closed: () => closed++ }, () => socket);
          session.connect("wss://example.test/ws/viewer", "ticket", SESSION_ID);
          socket.open();
          ask(session); // the server still waits for the ticket and would refuse any other frame
          expect(socket.sent.map((f) => f.body.case)).toEqual(["hello"]);
          socket.deliver({ body: { case: "authResult", value: { ok: true, peerId: "v1" } } });
          await vi.advanceTimersByTimeAsync(1_000);

          ask(session);
          expect(socket.sent.at(-1)?.body.case).toMatch(/^(ping|endSession)$/);
          await vi.advanceTimersByTimeAsync(1_000);
          if (answers) {
            socket.deliver({ body: { case: "pong", value: { timestampMs: 1n } } });
          }
          await vi.advanceTimersByTimeAsync(PROBE_TIMEOUT_MS);

          // The end needs its confirmation, not just any answer.
          const ending = socket.sent.some((f) => f.body.case === "endSession");
          expect(closed).toBe(answers && !ending ? 0 : 1);
          session.close();
        }
      }
    } finally {
      vi.useRealTimers();
    }
  });

  it("gives up a connection on which the server never says anything", () => {
    vi.useFakeTimers();
    try {
      const socket = new FakeSocket();
      let closed = 0;
      const session = new ViewerSession({ closed: () => closed++ }, () => socket);
      session.connect("wss://example.test/ws/viewer", "ticket", SESSION_ID);
      vi.advanceTimersByTime(CONNECT_TIMEOUT_MS - 1_000);
      expect(closed).toBe(0);
      vi.advanceTimersByTime(10_000);
      expect(closed).toBe(1);
    } finally {
      vi.useRealTimers();
    }
  });

  it("asks a silent connection, and gives it up when nothing comes back", async () => {
    vi.useFakeTimers();
    try {
      const socket = new FakeSocket();
      let closed = 0;
      const session = new ViewerSession({ closed: () => closed++ }, () => socket);
      session.connect("wss://example.test/ws/viewer", "ticket", SESSION_ID);
      socket.open();
      socket.deliver({ body: { case: "authResult", value: { ok: true } } });
      await vi.advanceTimersByTimeAsync(ASK_AFTER_MS + 5_000);
      const pings = () => socket.sent.filter((f) => f.body.case === "ping").length;
      expect(pings()).toBe(1);
      socket.deliver({ body: { case: "pong", value: { timestampMs: 1n } } });
      await vi.advanceTimersByTimeAsync(ASK_AFTER_MS + 5_000);
      expect(pings()).toBe(2); // silent again
      expect(closed).toBe(0);
      await vi.advanceTimersByTimeAsync(ASK_TIMEOUT_MS);
      expect(pings()).toBe(2);
      expect(closed).toBe(1); // after 40 seconds at most, not 90
    } finally {
      vi.useRealTimers();
    }
  });

  it("comes back with the resume token, and needs a ticket again once that is refused", async () => {
    const sockets: FakeSocket[] = [];
    const errors: string[] = [];
    const session = new ViewerSession({ error: (code) => errors.push(code) }, () => {
      const socket = new FakeSocket();
      sockets.push(socket);
      return socket;
    });
    const connect = async (ticket: string) => {
      session.connect("wss://example.test/ws/viewer", ticket, SESSION_ID);
      const socket = sockets.at(-1)!;
      socket.open();
      socket.deliver({ body: { case: "helloAck", value: {} } });
      await until(() => socket.sent.length > 1);
      const auth = socket.sent[1];
      return { socket, method: auth?.body.case === "authenticate" ? auth.body.value.method : undefined };
    };

    const first = await connect("ticket-1");
    expect(first.method).toMatchObject({ case: "viewerTicket", value: { ticket: "ticket-1" } });
    expect(session.canResume).toBe(false);
    first.socket.deliver({ body: { case: "authResult", value: { ok: true, resumeToken: "token-1" } } });
    await until(() => session.canResume);
    first.socket.close();
    await flush();

    const second = await connect("");
    expect(second.method).toMatchObject({ case: "resume", value: { sessionId: SESSION_ID, token: "token-1" } });
    second.socket.close(); // lost before the answer: the token still counts
    await flush();
    const third = await connect("");
    expect(third.method).toMatchObject({ case: "resume", value: { token: "token-1" } });

    third.socket.deliver({ body: { case: "error", value: { code: "AUTH_FAILED" } } });
    await until(() => !session.canResume);
    expect(errors).toEqual([]); // no reason to give up: the page gets a new ticket
    third.socket.close();
    await flush();
    const fourth = await connect("ticket-2");
    expect(fourth.method).toMatchObject({ case: "viewerTicket", value: { ticket: "ticket-2" } });
    fourth.socket.deliver({ body: { case: "error", value: { code: "SESSION_ENDED" } } });
    await until(() => errors.length > 0);
    expect(errors).toEqual(["SESSION_ENDED"]);
  });

  it("treats a silent connection as lost", () => {
    vi.useFakeTimers();
    try {
      const socket = new FakeSocket();
      let closed = 0;
      let closeCalls = 0;
      socket.close = () => void closeCalls++; // a dead connection never confirms the close
      const session = new ViewerSession({ closed: () => closed++ }, () => socket);
      session.connect("wss://example.test/ws/viewer", "t", SESSION_ID);
      socket.open();

      socket.deliver({ body: { case: "helloAck", value: { heartbeatSeconds: 30 } } });
      vi.advanceTimersByTime(IDLE_TIMEOUT_MS / 2);
      socket.deliver({ body: { case: "ping", value: { timestampMs: 1n } } }); // still alive
      vi.advanceTimersByTime(IDLE_TIMEOUT_MS - 1_000);
      expect(closed).toBe(0);

      vi.advanceTimersByTime(10_000); // three pings missed
      expect(closed).toBe(1);
      expect(closeCalls).toBe(1);
      expect(session.ready).toBe(false);
      vi.advanceTimersByTime(IDLE_TIMEOUT_MS);
      expect(closed).toBe(1); // reported once
    } finally {
      vi.useRealTimers();
    }
  });

  it("does not send payloads before the key exchange", async () => {
    const socket = new FakeSocket();
    const session = new ViewerSession({}, () => socket);
    session.connect("wss://example.test/ws/viewer", "t", SESSION_ID);
    socket.open();

    await session.send(create(SessionPayloadSchema, { body: { case: "chatMessage", value: { text: "too early" } } }));

    expect(socket.sent.filter((f) => f.body.case === "sessionData")).toHaveLength(0);
  });

  it("maps payloads to channels like the C# implementation", () => {
    expect(channelFor(create(SessionPayloadSchema, { body: { case: "pointerEvent", value: {} } }))).toBe(Channel.INPUT);
    expect(channelFor(create(SessionPayloadSchema, { body: { case: "frameAck", value: {} } }))).toBe(Channel.DISPLAY);
    expect(channelFor(create(SessionPayloadSchema, { body: { case: "inputStatus", value: {} } }))).toBe(Channel.DISPLAY);
    expect(channelFor(create(SessionPayloadSchema, {}))).toBe(Channel.UNSPECIFIED);
  });
});
