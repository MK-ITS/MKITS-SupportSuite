// SPDX-License-Identifier: AGPL-3.0-only
// Copyright (C) MK-ITSolutions and contributors

import { create } from "@bufbuild/protobuf";
import {
  type Monitor,
  type SessionPayload,
  SessionPayloadSchema,
  type VideoFrame,
  VideoCodec,
} from "./gen/mkits/v0/session_pb";
import { acceptableJpeg } from "./jpeg";
import { browserDecoderFactory, type DecoderFactory, H264Stream, supportsH264 } from "./video";
import { WheelAccumulator, wheelUnits } from "./wheel";

/**
 * The area inside the canvas element that shows the image (CSS object-fit: contain letterboxes it).
 * Returns offsets and size relative to the element.
 */
export function contentBox(elementWidth: number, elementHeight: number, imageWidth: number, imageHeight: number): { left: number; top: number; width: number; height: number } {
  if (imageWidth <= 0 || imageHeight <= 0) {
    return { left: 0, top: 0, width: elementWidth, height: elementHeight };
  }
  const scale = Math.min(elementWidth / imageWidth, elementHeight / imageHeight);
  const width = imageWidth * scale;
  const height = imageHeight * scale;
  return { left: (elementWidth - width) / 2, top: (elementHeight - height) / 2, width, height };
}

/** Converts a position in the image area to protocol coordinates (0..65535 per monitor). */
export function normalize(offsetX: number, offsetY: number, displayWidth: number, displayHeight: number): { x: number; y: number } {
  const clamp = (v: number) => Math.max(0, Math.min(65535, Math.round(v)));
  return {
    x: clamp((offsetX / Math.max(1, displayWidth)) * 65535),
    y: clamp((offsetY / Math.max(1, displayHeight)) * 65535),
  };
}

/** W3C modifier bits as in KeyEvent.modifiers (bit 0 shift, 1 ctrl, 2 alt, 3 meta). */
export function modifierBits(e: { shiftKey: boolean; ctrlKey: boolean; altKey: boolean; metaKey: boolean }): number {
  return (e.shiftKey ? 1 : 0) | (e.ctrlKey ? 2 : 0) | (e.altKey ? 4 : 0) | (e.metaKey ? 8 : 0);
}

/** Mouse button mask from PointerEvent.buttons (the browser uses the same bit order as the protocol). */
export function buttonMask(browserButtons: number): number {
  // Browser: 1 left, 2 right, 4 middle, 8 back, 16 forward – identical to the protocol.
  return browserButtons & 0x1f;
}

/** Quality presets offered in the toolbar (9.3); the agent clamps the frame rate to what it supports. */
export type QualityPreset = "speed" | "balanced" | "best";

/** The monitor to show after a new list: the current one if it still exists, otherwise the primary (as the agent does). */
export function shownMonitor(monitors: readonly { id: number; primary: boolean }[], current: number): number {
  if (monitors.length === 0 || monitors.some((m) => m.id === current)) {
    return current; // without any monitor (UAC prompt, lock screen) the agent goes on with this one afterwards
  }
  return (monitors.find((m) => m.primary) ?? monitors[0])?.id ?? 0;
}

/** Frame rate and image quality of a preset; unknown values fall back to "balanced". */
export function qualityFor(preset: string): { maxFps: number; preferQuality: boolean } {
  switch (preset) {
    case "speed":
      return { maxFps: 10, preferQuality: false }; // slow or metered connections
    case "best":
      return { maxFps: 30, preferQuality: true }; // smooth and sharp, several times the bandwidth
    default:
      return { maxFps: 15, preferQuality: false };
  }
}

/** Frames per second while the viewer's tab is in the background: enough to see the screen change on return. */
export const BACKGROUND_FPS = 1;

/**
 * The settings to ask for: while the tab is hidden nobody watches, so the customer's connection (often the slower one)
 * and both computers need not carry the full frame rate. Back in front, the full settings go out again – which also
 * brings a fresh keyframe.
 */
export function effectiveQuality(quality: { maxFps: number; preferQuality: boolean }, background: boolean): { maxFps: number; preferQuality: boolean } {
  return background ? { ...quality, maxFps: Math.min(quality.maxFps, BACKGROUND_FPS) } : quality;
}

/**
 * Keys and mouse buttons the viewer reported as pressed. When the canvas loses focus (Alt+Tab, a click on the toolbar,
 * another browser tab) their release never reaches the canvas, so the remote computer would keep them pressed – a stuck
 * Alt turns every later click into Alt+click. {@link release} returns what to release and forgets it.
 */
export class HeldInput {
  private readonly keys = new Set<string>();
  private buttons = 0;
  private x = 0;
  private y = 0;

  key(code: string, down: boolean): void {
    if (down) {
      this.keys.add(code);
    } else {
      this.keys.delete(code);
    }
  }

  mouse(x: number, y: number, buttons: number): void {
    this.x = x;
    this.y = y;
    this.buttons = buttons;
  }

  /**
   * The keys still pressed (only with `keys`; a lost pointer capture must not release a Shift held for Shift+click) and,
   * if a button is pressed, the position to release it at. Clears what it returns.
   */
  release(keys: boolean): { keys: string[]; releaseAt: { x: number; y: number } | null } {
    const result = { keys: keys ? [...this.keys] : [], releaseAt: this.buttons !== 0 ? { x: this.x, y: this.y } : null };
    if (keys) {
      this.keys.clear();
    }
    this.buttons = 0;
    return result;
  }
}

/**
 * Draws received frames on a canvas (scaled to fit) and turns mouse/keyboard events on the canvas into input
 * payloads. Acknowledges every drawn frame (flow control) via `send`.
 */
export class RemoteDisplay {
  private monitorId = 0;
  private lastMove = 0;
  private pendingMove: SessionPayload | null = null;
  private moveScheduled = false;
  private drawing = Promise.resolve();
  private readonly context: CanvasRenderingContext2D;
  private h264: H264Stream | null = null;
  private lastSequence = 0n;
  private codecs: VideoCodec[] = [];
  /** Set once this browser failed the agent's H.264 stream: JPEG for the rest of the page, reconnects included. */
  private h264Unusable = false;
  private started = false;
  private quality = qualityFor("balanced");
  private background = document.hidden; // a tab opened in the background starts slow
  private readonly held = new HeldInput();
  private readonly wheelX = new WheelAccumulator();
  private readonly wheelY = new WheelAccumulator();

  constructor(
    private readonly canvas: HTMLCanvasElement,
    private readonly send: (payload: SessionPayload) => void,
    private readonly decoders: DecoderFactory | null = browserDecoderFactory(),
  ) {
    const context = canvas.getContext("2d");
    if (!context) {
      throw new Error("Canvas 2D not available");
    }
    this.context = context;
    canvas.tabIndex = 0;
    this.attachInput();
  }

  /**
   * A new monitor list (on join, or after a monitor was plugged in or out). Keeps the shown monitor if it still exists –
   * otherwise the agent switched to the primary one, and so does the viewer. Returns the monitor now shown.
   */
  setMonitors(monitors: Monitor[]): number {
    this.monitorId = shownMonitor(monitors, this.monitorId);
    return this.monitorId;
  }

  /** Takes the picture away; frames that are still being decoded do not bring it back. */
  clear(): void {
    this.drawing = this.drawing.then(() => {
      this.h264?.close(); // it draws on its own, later than decode(); a new stream starts with a keyframe
      this.h264 = null;
      this.context.clearRect(0, 0, this.canvas.width, this.canvas.height);
    });
  }

  selectMonitor(id: number): void {
    this.monitorId = id;
    this.send(create(SessionPayloadSchema, { body: { case: "selectMonitor", value: { monitorId: id } } }));
  }

  /**
   * Starts the stream: announces H.264 if this browser can decode it (ADR-0027), otherwise the agent sends JPEG.
   * Called once the end-to-end keys exist.
   */
  async startStreaming(): Promise<void> {
    this.codecs = this.decoders && !this.h264Unusable && (await supportsH264()) ? [VideoCodec.H264, VideoCodec.JPEG] : [];
    this.started = true;
    this.sendQuality();
  }

  /** Decodes and draws one frame, then acknowledges it. Frames are drawn strictly in order. */
  showFrame(frame: VideoFrame): void {
    const gap = this.lastSequence !== 0n && frame.frameSequence !== this.lastSequence + 1n;
    this.lastSequence = frame.frameSequence;
    this.drawing = this.drawing.then(async () => {
      // H.264 frames still on the way after the switch to JPEG are dropped (and acknowledged below).
      if (frame.codec === VideoCodec.H264 && this.decoders && this.codecs.includes(VideoCodec.H264)) {
        this.h264 ??= this.createStream(this.decoders);
        this.h264.decode(frame.data, frame.keyframe, Number(frame.timestampUs), gap);
      } else if (frame.codec === VideoCodec.JPEG && acceptableJpeg(frame.data)) {
        // The size is checked before decoding: a small frame can declare a huge image (see jpeg.ts).
        const bitmap = await createImageBitmap(new Blob([frame.data as BlobPart], { type: "image/jpeg" }));
        if (this.canvas.width !== bitmap.width || this.canvas.height !== bitmap.height) {
          this.canvas.width = bitmap.width;
          this.canvas.height = bitmap.height;
        }
        this.context.drawImage(bitmap, 0, 0);
        bitmap.close();
      }
    }).catch(() => undefined) // a frame that cannot be decoded is dropped …
      .then(() => {
        // … but always acknowledged: the agent keeps only a few frames in flight and would otherwise stop sending.
        this.send(create(SessionPayloadSchema, { body: { case: "frameAck", value: { frameSequence: frame.frameSequence } } }));
      })
      .catch(() => undefined); // the chain must stay usable for the next frame
  }

  /** Applies a quality preset; sent right away once streaming has started. */
  setQuality(preset: string): void {
    this.quality = qualityFor(preset);
    if (this.started) {
      this.sendQuality();
    }
  }

  /**
   * This browser announced H.264 but cannot decode the agent's stream (a profile or level its decoder lacks, or a
   * broken hardware decoder): ask for JPEG for the rest of the session instead of showing a black screen.
   */
  private fallBackToJpeg(): void {
    this.h264Unusable = true; // the baseline probe in startStreaming() would say yes again after a reconnect
    this.codecs = [];
    this.h264?.close();
    this.h264 = null;
    this.sendQuality();
  }

  /** Re-sending the settings also asks the agent for a keyframe. */
  private sendQuality(): void {
    const quality = effectiveQuality(this.quality, this.background);
    this.send(create(SessionPayloadSchema, { body: { case: "qualitySettings", value: { ...quality, codecs: this.codecs } } }));
  }

  private createStream(decoders: DecoderFactory): H264Stream {
    const stream: H264Stream = new H264Stream(
      decoders,
      (decoded) => {
        if (this.h264 === stream) {
          this.drawDecoded(decoded);
        } else {
          decoded.close(); // late output of a stream that was given up
        }
      },
      () => this.sendQuality(),
      undefined,
      () => this.fallBackToJpeg(),
    );
    return stream;
  }

  private drawDecoded(decoded: { close(): void }): void {
    const frame = decoded as unknown as globalThis.VideoFrame;
    try {
      if (this.canvas.width !== frame.displayWidth || this.canvas.height !== frame.displayHeight) {
        this.canvas.width = frame.displayWidth;
        this.canvas.height = frame.displayHeight;
      }
      this.context.drawImage(frame, 0, 0);
    } finally {
      frame.close();
    }
  }

  private attachInput(): void {
    const canvas = this.canvas;
    const pointer = (e: PointerEvent, wheelY = 0, wheelX = 0) => {
      const rect = canvas.getBoundingClientRect();
      const box = contentBox(rect.width, rect.height, canvas.width, canvas.height);
      const { x, y } = normalize(e.clientX - rect.left - box.left, e.clientY - rect.top - box.top, box.width, box.height);
      const buttons = buttonMask(e.buttons);
      this.held.mouse(x, y, buttons);
      return create(SessionPayloadSchema, {
        body: { case: "pointerEvent", value: { monitorId: this.monitorId, x, y, buttons, wheelX, wheelY } },
      });
    };

    canvas.addEventListener("pointermove", (e) => {
      // At most ~60 moves per second; the last position always goes out.
      this.pendingMove = pointer(e);
      const now = performance.now();
      if (now - this.lastMove >= 16) {
        this.flushMove(now);
      } else if (!this.moveScheduled) {
        // One pending frame callback at a time; it sends the latest position.
        this.moveScheduled = true;
        requestAnimationFrame(() => {
          this.moveScheduled = false;
          this.flushMove(performance.now());
        });
      }
    });
    canvas.addEventListener("pointerdown", (e) => {
      canvas.focus();
      canvas.setPointerCapture(e.pointerId);
      this.flushMove(performance.now()); // a queued move must not arrive after this press or release
      this.send(pointer(e));
      e.preventDefault();
    });
    canvas.addEventListener("pointerup", (e) => {
      this.flushMove(performance.now()); // a queued move with the button still down would otherwise press it again
      this.send(pointer(e));
      e.preventDefault();
    });
    canvas.addEventListener("contextmenu", (e) => e.preventDefault());
    // The mouse's back and forward buttons go to the customer's computer (pointer buttons 8 and 16); in Chrome and Edge
    // they would also navigate this page away – its default action of mouseup, which can be cancelled.
    const sideButton = (e: MouseEvent) => {
      if (e.button === 3 || e.button === 4) {
        e.preventDefault();
      }
    };
    canvas.addEventListener("mouseup", sideButton);
    canvas.addEventListener("auxclick", sideButton);
    canvas.addEventListener("wheel", (e) => {
      e.preventDefault();
      const now = performance.now();
      this.flushMove(now);
      // The browser's deltaY > 0 scrolls down, the protocol's wheel_y > 0 up; deltaX > 0 and wheel_x > 0 both mean right.
      const wheelY = this.wheelY.take(-wheelUnits(e.deltaY, e.deltaMode), now);
      const wheelX = this.wheelX.take(wheelUnits(e.deltaX, e.deltaMode), now);
      if (wheelX !== 0 || wheelY !== 0) {
        this.send(pointer(e as unknown as PointerEvent, wheelY, wheelX));
      }
    }, { passive: false });

    const key = (e: KeyboardEvent, down: boolean) => {
      if (!e.code) {
        return;
      }
      this.held.key(e.code, down);
      this.send(create(SessionPayloadSchema, {
        body: { case: "keyEvent", value: { code: e.code, key: e.key, down, modifiers: modifierBits(e), textMode: false } },
      }));
      e.preventDefault();
    };
    canvas.addEventListener("keydown", (e) => key(e, true));
    canvas.addEventListener("keyup", (e) => key(e, false));

    // Releases that will never arrive: focus moved elsewhere, or the browser took the pointer away.
    canvas.addEventListener("blur", () => this.releaseHeld(true));
    window.addEventListener("blur", () => this.releaseHeld(true));
    document.addEventListener("visibilitychange", () => {
      if (document.hidden) {
        this.releaseHeld(true);
      }
      if (this.background !== document.hidden) {
        this.background = document.hidden;
        if (this.started) {
          this.sendQuality();
        }
      }
    });
    canvas.addEventListener("pointercancel", () => this.releaseHeld(false));
    canvas.addEventListener("lostpointercapture", () => this.releaseHeld(false));
  }

  /** Sends a release for every button and, with `keys`, every key still pressed (see {@link HeldInput}). */
  private releaseHeld(keys: boolean): void {
    const { keys: codes, releaseAt } = this.held.release(keys);
    for (const code of codes) {
      this.send(create(SessionPayloadSchema, {
        body: { case: "keyEvent", value: { code, key: "", down: false, modifiers: 0, textMode: false } },
      }));
    }
    this.flushMove(performance.now()); // a queued move goes out first, never after the release
    if (releaseAt) {
      this.send(create(SessionPayloadSchema, {
        body: { case: "pointerEvent", value: { monitorId: this.monitorId, x: releaseAt.x, y: releaseAt.y, buttons: 0, wheelX: 0, wheelY: 0 } },
      }));
    }
  }

  private flushMove(now: number): void {
    if (this.pendingMove) {
      this.send(this.pendingMove);
      this.pendingMove = null;
      this.lastMove = now;
    }
  }
}
