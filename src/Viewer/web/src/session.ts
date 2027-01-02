// SPDX-License-Identifier: AGPL-3.0-only
// Copyright (C) MK-ITSolutions and contributors

import { create, fromBinary, type MessageInitShape, toBinary } from "@bufbuild/protobuf";
import {
  type Frame,
  FrameSchema,
  PeerRole,
  SessionStatus,
} from "./gen/mkits/v0/frame_pb";
import { Channel, type SessionPayload, SessionPayloadSchema } from "./gen/mkits/v0/session_pb";
import { computeSecurityCode, type E2EKeyPair, establish, generateKeyPair, type SessionCipher, verifyDeviceSignature } from "./crypto";
import { type ParticipantsView, participantsView } from "./participants";

type FrameBody = NonNullable<MessageInitShape<typeof FrameSchema>["body"]>;

/** Protocol major/minor this viewer speaks (src/Common/.../ProtocolVersion.cs). */
export const PROTOCOL_MAJOR = 0;
export const PROTOCOL_MINOR = 12;
/** Without any frame for this long the connection counts as lost (three missed server pings). */
export const IDLE_TIMEOUT_MS = 90_000;
const WATCHDOG_INTERVAL_MS = 5_000;
/** A new connection on which the server has not said anything for this long does not work: try another one. */
export const CONNECT_TIMEOUT_MS = 20_000;
/** After this long without any frame the server is asked whether it is still there ({@link ViewerSession.probe}). */
export const ASK_AFTER_MS = 15_000;
/** How long it may take to answer then: longer than on request, a large picture on a slow line may be in front. */
export const ASK_TIMEOUT_MS = 20_000;
/** How long the server may take to answer a {@link ViewerSession.probe} or to confirm the end of the session. */
export const PROBE_TIMEOUT_MS = 8_000;

/** Largest serialized payload sent (one relay message of 1 MiB minus envelope) – mirrors FrameCodec.MaxPayloadSize. */
export const MAX_PAYLOAD_SIZE = 1024 * 1024 - 16 * 1024;

/** Whether a payload fits into one relay message. */
export function payloadFits(payload: SessionPayload): boolean {
  return toBinary(SessionPayloadSchema, payload).length <= MAX_PAYLOAD_SIZE;
}
export const SUB_PROTOCOL = "mkits.v0";

/** What the UI needs to know. All callbacks are optional. */
export interface ViewerEvents {
  status?(status: SessionStatus, endReason?: string): void;
  securityCode?(code: string): void;
  /** The keys of an established session were dropped (the agent reconnected); a new key exchange follows. */
  keysReset?(): void;
  /** Somebody joined or left the session, or mouse and keyboard changed hands. */
  participants?(view: ParticipantsView): void;
  payload?(payload: SessionPayload): void;
  error?(code: string): void;
  closed?(): void;
}

/** Minimal WebSocket surface (lets tests use a fake). */
export interface SocketLike {
  binaryType: string;
  readonly readyState: number;
  onopen: ((ev: unknown) => void) | null;
  onmessage: ((ev: { data: unknown }) => void) | null;
  onclose: ((ev: unknown) => void) | null;
  send(data: Uint8Array): void;
  close(): void;
}

/** Payload channel for a payload (docs/protocol.md §5) – mirrors Common/Protocol/PayloadChannels.cs. */
export function channelFor(payload: SessionPayload): Channel {
  switch (payload.body.case) {
    case "videoFrame":
      return Channel.VIDEO;
    case "pointerEvent":
    case "keyEvent":
    case "specialKey":
      return Channel.INPUT;
    case "monitorList":
    case "selectMonitor":
    case "qualitySettings":
    case "frameAck":
    case "inputStatus":
      return Channel.DISPLAY;
    case "clipboardText":
      return Channel.CLIPBOARD;
    case "fileOffer":
    case "fileDecision":
    case "fileChunk":
    case "fileComplete":
    case "fileCancel":
    case "fileAck":
      return Channel.FILE;
    case "chatMessage":
    case "chatNotShown":
      return Channel.CHAT;
    case "shellOpen":
    case "shellData":
    case "shellResize":
    case "shellExit":
    case "shellAck":
      return Channel.SHELL;
    default:
      return Channel.UNSPECIFIED;
  }
}

/**
 * The supporter's side of a session: handshake with a one-time viewer ticket, waits for consent, starts the
 * E2E key exchange when the session becomes active, then encrypts/decrypts session-plane payloads.
 * The server never sees plaintext payloads.
 */
export class ViewerSession {
  private socket: SocketLike | null = null;
  private keyPair: E2EKeyPair | null = null;
  private cipher: SessionCipher | null = null;
  private sessionId = "";
  private deviceKey: Uint8Array | null = null;
  private sendQueue: Promise<void> = Promise.resolve();
  private receiveQueue: Promise<void> = Promise.resolve();
  private status: SessionStatus = SessionStatus.UNSPECIFIED;
  private lastReceived = 0;
  private heard = false;
  /** When the server was asked because of the silence; answered by any frame after it. */
  private askedAt = 0;
  /** From the server with every connection: brings this viewer back after a lost one (empty: a ticket is needed). */
  private resumeToken = "";
  private resuming = false;
  private viewerId = "";
  private participants: ParticipantsView | null = null;
  private endRequested = false;
  /** The server accepted the ticket: before that it expects `Hello` and `Authenticate` only, and refuses anything else. */
  private authenticated = false;
  private watchdog: ReturnType<typeof setInterval> | null = null;

  get currentStatus(): SessionStatus {
    return this.status;
  }

  constructor(private readonly events: ViewerEvents, private readonly openSocket: (url: string, protocol: string) => SocketLike) {}

  /** True once the key exchange finished and payloads can be sent. */
  get ready(): boolean {
    return this.cipher !== null;
  }

  /** After a lost connection {@link connect} works without a ticket, and the customer is not asked again. */
  get canResume(): boolean {
    return this.resumeToken !== "";
  }

  /** `ticket` is not used while {@link canResume}. `deviceKey` (SPKI): permanent device sessions – the agent's key exchange must carry a valid device signature. */
  connect(url: string, ticket: string, sessionId: string, deviceKey?: Uint8Array): void {
    this.sessionId = sessionId;
    this.deviceKey = deviceKey && deviceKey.length > 0 ? deviceKey : null;
    const socket = this.openSocket(url, SUB_PROTOCOL);
    socket.binaryType = "arraybuffer";
    this.socket = socket;

    this.lastReceived = performance.now();
    this.heard = false;
    this.askedAt = 0;
    this.resuming = false;
    this.authenticated = false;
    this.watchdog = setInterval(() => this.checkAlive(), WATCHDOG_INTERVAL_MS);
    socket.onopen = () => {
      this.sendFrame({ case: "hello", value: { protocolMajor: PROTOCOL_MAJOR, protocolMinor: PROTOCOL_MINOR, role: PeerRole.VIEWER, platform: "browser", productVersion: "web" } });
    };
    socket.onmessage = (event) => {
      if (!(event.data instanceof ArrayBuffer)) {
        return;
      }
      this.lastReceived = performance.now();
      this.heard = true;
      const data = new Uint8Array(event.data);
      // Process strictly in order (decryption is async, sequence numbers must be checked in order).
      this.receiveQueue = this.receiveQueue.then(() => this.onFrame(socket, data, ticket)).catch(() => undefined);
    };
    // What arrived before the close is handled first: decrypting takes a moment, and behind a few pictures there may be
    // the server's reason ("denied", "session ended"). Reported too early, the page reconnected although it was refused.
    socket.onclose = () => void this.receiveQueue.then(() => {
      if (this.socket === socket) {
        this.lost();
      }
    });
  }

  /**
   * The server pings every 30 s; nothing at all for {@link IDLE_TIMEOUT_MS} means the connection is dead even if the
   * browser has not noticed (sleeping laptop, network switch) – say so instead of showing a frozen picture. After
   * {@link ASK_AFTER_MS} it is asked, so this usually shows within 35 seconds.
   */
  private checkAlive(): void {
    const silent = performance.now() - this.lastReceived;
    if (silent > (this.heard ? IDLE_TIMEOUT_MS : CONNECT_TIMEOUT_MS)) {
      this.lost();
    } else if (silent >= ASK_AFTER_MS && this.askedAt <= this.lastReceived) {
      this.askedAt = performance.now();
      this.probe(ASK_TIMEOUT_MS);
    }
  }

  /**
   * Checks an open connection now instead of waiting for {@link IDLE_TIMEOUT_MS}: after a network switch the old one is
   * usually dead, but nothing says so. Any frame counts as an answer.
   */
  probe(timeoutMs = PROBE_TIMEOUT_MS): void {
    const socket = this.socket;
    if (!socket || !this.authenticated) {
      return; // still connecting (its own limit), or lost already
    }
    const asked = performance.now(); // not Date.now(): the computer's clock may be corrected at any moment
    this.sendFrame({ case: "ping", value: { timestampMs: BigInt(Date.now()) } });
    setTimeout(() => {
      if (this.socket === socket && this.lastReceived < asked) {
        this.lost();
      }
    }, timeoutMs);
  }

  private lost(): void {
    if (this.watchdog !== null) {
      clearInterval(this.watchdog);
      this.watchdog = null;
    }
    const socket = this.socket;
    if (socket) {
      socket.onmessage = null;
      socket.onclose = null;
      socket.close(); // a dead connection may never finish the closing handshake: do not wait for onclose
    }
    this.socket = null;
    this.cipher = null;
    this.keyPair = null;
    this.authenticated = false;
    this.participants = null;
    this.events.closed?.();
  }

  /**
   * Encrypts and sends a payload to the agent. Ignored until the key exchange is complete, and for a payload above
   * {@link MAX_PAYLOAD_SIZE} (the relay would close the connection; check {@link payloadFits} where it can happen).
   */
  send(payload: SessionPayload): Promise<void> {
    const cipher = this.cipher;
    if (!cipher) {
      return Promise.resolve();
    }
    const channel = channelFor(payload);
    const plaintext = toBinary(SessionPayloadSchema, payload);
    if (plaintext.length > MAX_PAYLOAD_SIZE) {
      return Promise.resolve();
    }
    // Serialize: sequence numbers must reach the wire in the order they were assigned.
    this.sendQueue = this.sendQueue.then(async () => {
      const { sequence, ciphertext } = await cipher.encrypt(channel, plaintext);
      if (this.cipher !== cipher) {
        return; // keys replaced or connection lost meanwhile: nobody could read it, and a new connection is not ready for it
      }
      this.sendFrame({ case: "sessionData", value: { sessionId: this.sessionId, channel, sequence, ciphertext } });
    }).catch(() => undefined);
    return this.sendQueue;
  }

  /**
   * Ends the session for everyone (supporter action). Remembered until the server confirms it: on a connection that is
   * gone the wish would get lost, and the reconnect would join the session again.
   */
  end(): void {
    this.endRequested = true;
    this.sendEnd();
  }

  /** Asks the server to end the session, if there is an open connection; one that does not confirm it is dead. */
  private sendEnd(): void {
    const socket = this.socket;
    if (!socket || !this.authenticated) {
      return; // sent once a connection is authenticated
    }
    this.sendFrame({ case: "endSession", value: { sessionId: this.sessionId, reason: "ended_by_supporter" } });
    setTimeout(() => {
      if (this.socket === socket && this.status !== SessionStatus.ENDED) {
        this.lost();
      }
    }, PROBE_TIMEOUT_MS);
  }

  /** Asks for mouse and keyboard; the answer is the next list of participants. */
  takeControl(): void {
    if (this.authenticated) {
      this.sendFrame({ case: "takeControl", value: { sessionId: this.sessionId } });
    }
  }

  close(): void {
    this.socket?.close();
  }

  private async onFrame(socket: SocketLike, data: Uint8Array, ticket: string): Promise<void> {
    if (this.socket !== socket) {
      return; // left over from a connection that was given up
    }
    let frame: Frame;
    try {
      frame = fromBinary(FrameSchema, data);
    } catch {
      return;
    }

    const body = frame.body;
    switch (body.case) {
      case "helloAck":
        this.resuming = this.canResume;
        this.sendFrame({
          case: "authenticate",
          value: { method: this.resuming ? { case: "resume", value: { sessionId: this.sessionId, token: this.resumeToken } } : { case: "viewerTicket", value: { ticket } } },
        });
        break;
      case "authResult":
        if (!body.value.ok) {
          this.events.error?.("AUTH_FAILED");
          break;
        }
        this.authenticated = true;
        this.viewerId = body.value.peerId;
        this.resuming = false;
        this.resumeToken = body.value.resumeToken;
        if (this.endRequested) {
          this.sendEnd(); // ended while the connection was lost or being made
        }
        break;
      case "sessionState":
        await this.onState(socket, body.value.status, body.value.endReason);
        break;
      case "sessionParticipants": {
        const view = participantsView(body.value, this.viewerId, this.participants);
        if (view) {
          this.participants = view;
          this.events.participants?.(view);
        }
        break;
      }
      case "keyExchange":
        await this.onKeyExchange(socket, body.value.ephemeralPublicKey, body.value.deviceSignature);
        break;
      case "sessionData": {
        const cipher = this.cipher;
        if (!cipher) {
          return;
        }
        const plaintext = await cipher.decrypt(body.value.channel, body.value.sequence, body.value.ciphertext);
        if (!plaintext || this.socket !== socket) {
          return;
        }
        let payload: SessionPayload;
        try {
          payload = fromBinary(SessionPayloadSchema, plaintext);
        } catch {
          return;
        }
        if (channelFor(payload) === body.value.channel) {
          this.events.payload?.(payload);
        }
        break;
      }
      case "ping":
        this.sendFrame({ case: "pong", value: { timestampMs: body.value.timestampMs } });
        break;
      case "error":
        if (this.resuming) {
          this.resuming = false;
          this.resumeToken = ""; // too late for that: the server closes, and the next attempt gets a new ticket
          break;
        }
        this.events.error?.(body.value.code);
        break;
      default:
        break;
    }
  }

  private async onState(socket: SocketLike, status: SessionStatus, endReason: string): Promise<void> {
    this.status = status;
    this.events.status?.(status, endReason || undefined);

    if (this.cipher !== null) {
      // Whatever happens next, the keys of this session are gone: transfers in progress cannot continue.
      this.cipher = null;
      this.events.keysReset?.();
    }
    if (status === SessionStatus.ACTIVE) {
      // Sent when consent was granted and again after the agent reconnected (it lost its keys):
      // start a fresh key exchange – old keys are never reused.
      const keyPair = await generateKeyPair();
      if (this.socket !== socket) {
        return; // lost meanwhile
      }
      this.keyPair = keyPair;
      this.sendFrame({ case: "keyExchange", value: { sessionId: this.sessionId, ephemeralPublicKey: keyPair.publicKey } });
    }
  }

  private async onKeyExchange(socket: SocketLike, agentPublicKey: Uint8Array, deviceSignature: Uint8Array): Promise<void> {
    const own = this.keyPair;
    if (!own) {
      return;
    }
    const signed = this.deviceKey === null || await verifyDeviceSignature(this.deviceKey, agentPublicKey, deviceSignature);
    if (this.socket !== socket) {
      return; // lost meanwhile: an error of the old connection must not stop the new one
    }
    if (!signed) {
      // Not the enrolled device (or a man in the middle): never talk to it.
      this.cipher = null;
      this.events.error?.("DEVICE_SIGNATURE_INVALID");
      return;
    }
    let keys: { cipher: SessionCipher; code: string } | null = null;
    try {
      keys = {
        cipher: await establish(own, this.sessionId, agentPublicKey),
        code: await computeSecurityCode(this.sessionId, agentPublicKey, own.publicKey),
      };
    } catch {
      // reported below, unless the connection is gone
    }
    if (this.socket !== socket) {
      return; // lost meanwhile: with these keys the page would look connected
    }
    if (keys === null) {
      this.events.error?.("KEY_EXCHANGE_FAILED");
      return;
    }
    this.cipher = keys.cipher;
    this.events.securityCode?.(keys.code);
  }

  private sendFrame(body: FrameBody): void {
    if (this.socket && this.socket.readyState === 1) {
      this.socket.send(toBinary(FrameSchema, create(FrameSchema, { body })));
    }
  }
}

export { SessionStatus };
