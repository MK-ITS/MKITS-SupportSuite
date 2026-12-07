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
     * Captures and encodes [monitorId] as JPEG with [quality] (1–100), at most [ScreenStreamer.MAX_IMAGE_BYTES] large.
     * `null` if nothing can be captured right now.
     */
    fun capture(monitorId: Int, quality: Int): EncodedFrame?
}
