// SPDX-License-Identifier: AGPL-3.0-only
// Copyright (C) MK-ITSolutions and contributors

package tech.mkitsolutions.supportsuite.agent

import android.graphics.Bitmap
import android.graphics.Paint
import android.graphics.Rect
import android.media.MediaCodec
import android.media.MediaCodecInfo
import android.media.MediaCodecList
import android.media.MediaFormat
import android.view.Surface
import tech.mkitsolutions.supportsuite.core.screen.EncodedFrame
import tech.mkitsolutions.supportsuite.protocol.v0.VideoCodec
import java.io.Closeable

/**
 * One supporter's H.264 stream (ADR-0027): a MediaCodec encoder (hardware where the device has one) fed through its
 * input surface. Annex B output; every keyframe carries SPS/PPS, because the viewer reads the codec from them. A keyframe
 * is forced by starting a new encoder (as on Windows). Not thread-safe: the caller serializes.
 */
class H264Encoder private constructor(
    /** Size of the source images this encoder was made for. */
    val sourceWidth: Int,
    val sourceHeight: Int,
    private val width: Int,
    private val height: Int,
    private val codec: MediaCodec,
    private val surface: Surface,
) : Closeable {
    private val info = MediaCodec.BufferInfo()
    private val target = Rect(0, 0, width, height)
    private val paint = Paint(Paint.FILTER_BITMAP_FLAG)
    private var config: ByteArray? = null
    private var pending = 0
    private var pendingSince = 0L

    /**
     * Encodes [image] and returns the next access unit, or `null` if the encoder needs longer (the unit then comes with
     * a later call – units are never dropped or reordered).
     */
    fun encode(image: Bitmap): EncodedFrame? {
        val now = System.nanoTime()
        if (pending > 0 && now - pendingSince > STALL_NANOS) {
            pending = 0 // the encoder dropped an input (allowed for surfaces): do not wait for it forever
        }

        if (pending == 0) {
            val canvas = surface.lockHardwareCanvas()
            try {
                canvas.drawBitmap(image, null, target, paint)
            } finally {
                surface.unlockCanvasAndPost(canvas)
            }

            pending++
            pendingSince = now
        }

        val deadline = now + WAIT_NANOS
        while (System.nanoTime() < deadline) {
            val index = codec.dequeueOutputBuffer(info, DEQUEUE_MICROS)
            if (index == MediaCodec.INFO_OUTPUT_FORMAT_CHANGED) {
                // Many encoders announce SPS/PPS here (csd-0/csd-1) instead of in a codec-config buffer.
                parameterSetsOf(codec.outputFormat)?.let { config = it }
                continue
            }

            if (index < 0) {
                continue // try again later
            }

            val buffer = codec.getOutputBuffer(index)
            val flags = info.flags
            val data = if (buffer == null || info.size <= 0) {
                null
            } else {
                ByteArray(info.size).also {
                    buffer.position(info.offset)
                    buffer.get(it)
                }
            }

            codec.releaseOutputBuffer(index, false)
            if (data == null) {
                continue // nothing usable in this buffer
            }

            if (flags and MediaCodec.BUFFER_FLAG_CODEC_CONFIG != 0) {
                config = data
                continue
            }

            pending = maxOf(0, pending - 1)
            val keyframe = flags and MediaCodec.BUFFER_FLAG_KEY_FRAME != 0
            val parameterSets = config
            val unit = if (keyframe && parameterSets != null && !hasSps(data)) parameterSets + data else data
            return EncodedFrame(VideoCodec.VIDEO_CODEC_H264, width, height, unit, keyframe)
        }

        return null
    }

    override fun close() {
        try {
            codec.stop()
        } catch (e: IllegalStateException) {
            // already stopped or in an error state: releasing is all that is left
        }

        codec.release()
        surface.release()
    }

    companion object {
        private const val MIME = MediaFormat.MIMETYPE_VIDEO_AVC
        private const val WAIT_NANOS = 150_000_000L
        private const val STALL_NANOS = 1_000_000_000L
        private const val DEQUEUE_MICROS = 10_000L
        private const val I_FRAME_INTERVAL_SECONDS = 10

        /** Whether the device can encode H.264 at all. */
        val available: Boolean by lazy {
            MediaCodecList(MediaCodecList.REGULAR_CODECS).codecInfos.any { info -> info.isEncoder && info.supportedTypes.any { it.equals(MIME, ignoreCase = true) } }
        }

        /**
         * A started encoder for images of [sourceWidth] × [sourceHeight]; the encoded size is rounded down to a multiple
         * of 16 (some hardware encoders need it). `null` if the device has no encoder for that size or none is free.
         */
        fun create(sourceWidth: Int, sourceHeight: Int, quality: Int): H264Encoder? {
            val width = sourceWidth / 16 * 16
            val height = sourceHeight / 16 * 16
            if (width < 16 || height < 16) {
                return null
            }

            // Bits per pixel and second at up to 30 fps: legible text at "balanced", sharper with "best quality".
            val bitsPerPixel = if (quality >= 80) 0.25 else 0.12
            val format = MediaFormat.createVideoFormat(MIME, width, height).apply {
                setInteger(MediaFormat.KEY_COLOR_FORMAT, MediaCodecInfo.CodecCapabilities.COLOR_FormatSurface)
                setInteger(MediaFormat.KEY_BIT_RATE, (width * height * 30 * bitsPerPixel / 4).toInt().coerceIn(500_000, 12_000_000))
                setInteger(MediaFormat.KEY_FRAME_RATE, 30)
                setInteger(MediaFormat.KEY_I_FRAME_INTERVAL, I_FRAME_INTERVAL_SECONDS)
                setInteger(MediaFormat.KEY_PROFILE, MediaCodecInfo.CodecProfileLevel.AVCProfileBaseline)
                setInteger(MediaFormat.KEY_PREPEND_HEADER_TO_SYNC_FRAMES, 1)
            }

            val name = MediaCodecList(MediaCodecList.REGULAR_CODECS).findEncoderForFormat(format) ?: return null
            val codec = try {
                MediaCodec.createByCodecName(name)
            } catch (e: Exception) {
                return null // encoder busy or gone
            }

            return try {
                codec.configure(format, null, null, MediaCodec.CONFIGURE_FLAG_ENCODE)
                val surface = codec.createInputSurface()
                codec.start()
                H264Encoder(sourceWidth, sourceHeight, width, height, codec, surface)
            } catch (e: Exception) {
                codec.release()
                null // e.g. too many encoder instances, size not supported
            }
        }

        /** SPS and PPS (Annex B) from an output format, if the encoder put them there. */
        private fun parameterSetsOf(format: MediaFormat): ByteArray? {
            val parts = listOf("csd-0", "csd-1").mapNotNull { key ->
                format.getByteBuffer(key)?.let { buffer ->
                    val copy = buffer.duplicate()
                    ByteArray(copy.remaining()).also { copy.get(it) }
                }
            }

            return if (parts.isEmpty()) null else parts.reduce { all, part -> all + part }
        }

        /** Whether an Annex B access unit contains a sequence parameter set (NAL type 7). */
        internal fun hasSps(data: ByteArray): Boolean {
            var i = 0
            while (i + 3 < data.size) {
                if (data[i].toInt() == 0 && data[i + 1].toInt() == 0 && data[i + 2].toInt() == 1) {
                    if (data[i + 3].toInt() and 0x1F == 7) {
                        return true
                    }

                    i += 3
                } else {
                    i++
                }
            }

            return false
        }
    }
}
