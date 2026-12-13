// SPDX-License-Identifier: AGPL-3.0-only
// Copyright (C) MK-ITSolutions and contributors

package tech.mkitsolutions.supportsuite.core.screen

import tech.mkitsolutions.supportsuite.protocol.v0.VideoCodec

/** A screen the supporter can watch (on a phone: the built-in display). */
data class MonitorDescriptor(val id: Int, val name: String, val width: Int, val height: Int, val primary: Boolean)

/** An encoded screen image. */
class EncodedFrame(val codec: VideoCodec, val width: Int, val height: Int, val data: ByteArray, val keyframe: Boolean)

/**
 * Platform screen capture and encoding (`IScreenSource` in the C# agent core); on Android: MediaProjection. Called from
 * the streaming loop, one call at a time.
 */
interface ScreenSource {
    /** The screens that can be captured right now; empty while capturing is not allowed (yet). */
    fun monitors(): List<MonitorDescriptor>

    /**
     * Captures and encodes [monitorId] as JPEG with [quality] (1–100), preferably at most
     * [ScreenStreamer.TARGET_JPEG_BYTES] large (larger images are sent in parts, up to [ScreenStreamer.MAX_IMAGE_BYTES]).
     * `null` if nothing can be captured right now.
     */
    fun capture(monitorId: Int, quality: Int): EncodedFrame?

    /** Codecs this source can encode as a continuous stream (besides JPEG, which every source supports). */
    fun streamCodecs(): Set<VideoCodec> = emptySet()

    /**
     * The next frame of a continuous stream (H.264): one encoder per [streamKey] (the supporter), frames depend on the
     * previous ones, [keyframe] forces a self-contained frame. `null` if nothing could be captured. A source may answer
     * with a JPEG frame when it cannot encode the stream (every viewer decodes JPEG frames in between).
     */
    fun captureStream(monitorId: Int, streamKey: String, codec: VideoCodec, quality: Int, keyframe: Boolean): EncodedFrame? = null

    /** The stream ended (supporter gone, codec changed, session over): its encoder can be released. */
    fun releaseStream(streamKey: String) {}
}
