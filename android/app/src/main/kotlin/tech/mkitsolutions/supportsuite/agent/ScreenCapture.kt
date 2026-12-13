// SPDX-License-Identifier: AGPL-3.0-only
// Copyright (C) MK-ITSolutions and contributors

package tech.mkitsolutions.supportsuite.agent

import android.content.Context
import android.graphics.Bitmap
import android.graphics.PixelFormat
import android.hardware.display.DisplayManager
import android.hardware.display.VirtualDisplay
import android.media.ImageReader
import android.media.projection.MediaProjection
import android.os.Handler
import android.os.Looper
import android.view.Display
import android.view.Surface
import tech.mkitsolutions.supportsuite.core.screen.EncodedFrame
import tech.mkitsolutions.supportsuite.core.screen.MonitorDescriptor
import tech.mkitsolutions.supportsuite.core.screen.ScreenSource
import tech.mkitsolutions.supportsuite.core.screen.ScreenStreamer
import tech.mkitsolutions.supportsuite.protocol.v0.VideoCodec
import java.io.ByteArrayOutputStream
import java.io.Closeable

/**
 * The screen as the supporter sees it: a MediaProjection (which the customer allowed in the system dialog) mirrored
 * into an [ImageReader], encoded on demand as JPEG (shared) or H.264 (one [H264Encoder] per supporter, ADR-0027). The
 * image is scaled down to at most [MAX_EDGE] pixels on the long side; a rotation resizes the capture. Stops for good
 * when the projection stops (customer or system), see [onStopped].
 */
class ScreenCapture(
    context: Context,
    private val projection: MediaProjection,
    private val onResized: () -> Unit,
    private val onStopped: () -> Unit,
) : ScreenSource, Closeable {
    private val lock = Any()
    private val handler = Handler(Looper.getMainLooper())
    private val display: Display = context.getSystemService(DisplayManager::class.java).getDisplay(Display.DEFAULT_DISPLAY)
    private val densityDpi = context.resources.displayMetrics.densityDpi
    private var size = currentSize()
    private var reader = newReader(size)
    private var virtualDisplay: VirtualDisplay? = null
    private var lastImage: Bitmap? = null
    private val encoded = HashMap<Int, EncodedFrame>()
    private val streams = HashMap<String, H264Encoder>()
    private var closed = false

    init {
        // Android 14+ requires the callback before the virtual display; the system ends a projection e.g. from the
        // status bar or when the screen locks.
        projection.registerCallback(
            object : MediaProjection.Callback() {
                override fun onStop() {
                    close()
                    onStopped()
                }
            },
            handler,
        )
        virtualDisplay = projection.createVirtualDisplay(
            "mkits-support", size.width, size.height, densityDpi, DisplayManager.VIRTUAL_DISPLAY_FLAG_AUTO_MIRROR,
            reader.surface, null, handler,
        )
    }

    override fun monitors(): List<MonitorDescriptor> = synchronized(lock) {
        if (closed) emptyList() else listOf(MonitorDescriptor(MONITOR_ID, display.name.orEmpty(), size.fullWidth, size.fullHeight, primary = true))
    }

    override fun capture(monitorId: Int, quality: Int): EncodedFrame? {
        var resized = false
        val frame = synchronized(lock) {
            if (closed || monitorId != MONITOR_ID) {
                return null
            }

            resized = followRotation()
            takeImage()
            val image = lastImage ?: return null
            encoded.getOrPut(quality) { encode(image, quality) }
        }

        if (resized) {
            onResized()
        }

        return frame
    }

    override fun streamCodecs(): Set<VideoCodec> = if (H264Encoder.available) setOf(VideoCodec.VIDEO_CODEC_H264) else emptySet()

    override fun captureStream(monitorId: Int, streamKey: String, codec: VideoCodec, quality: Int, keyframe: Boolean): EncodedFrame? {
        var resized = false
        val frame = synchronized(lock) {
            if (closed || monitorId != MONITOR_ID || codec != VideoCodec.VIDEO_CODEC_H264) {
                return null
            }

            resized = followRotation()
            takeImage()
            val image = lastImage ?: return null
            var encoder = streams[streamKey]
            if (encoder != null && (keyframe || encoder.sourceWidth != image.width || encoder.sourceHeight != image.height)) {
                streams.remove(streamKey)?.close() // a new encoder starts with a keyframe
                encoder = null
            }

            if (encoder == null && streams.size < MAX_STREAMS) {
                encoder = H264Encoder.create(image.width, image.height, quality)?.also { streams[streamKey] = it }
            }

            // No encoder (none free on this device): JPEG frames in between, which every viewer decodes.
            if (encoder != null) encoder.encode(image) else encoded.getOrPut(quality) { encode(image, quality) }
        }

        if (resized) {
            onResized()
        }

        return frame
    }

    override fun releaseStream(streamKey: String) {
        synchronized(lock) {
            streams.remove(streamKey)?.close()
        }
    }

    override fun close() {
        synchronized(lock) {
            if (closed) {
                return
            }

            closed = true
            streams.values.forEach { it.close() }
            streams.clear()
            virtualDisplay?.release()
            virtualDisplay = null
            reader.close()
            lastImage?.recycle()
            lastImage = null
            encoded.clear()
        }

        projection.stop()
    }

    /** A rotation changes the screen's shape: resize the mirror (and its reader) to match. */
    private fun followRotation(): Boolean {
        val now = currentSize()
        if (now == size) {
            return false
        }

        val old = reader
        size = now
        reader = newReader(now)
        virtualDisplay?.resize(now.width, now.height, densityDpi)
        virtualDisplay?.surface = reader.surface
        old.close()
        return true
    }

    /** The newest image, if the screen changed since the last call (the reader only delivers changes). */
    private fun takeImage() {
        val image = reader.acquireLatestImage() ?: return
        try {
            val plane = image.planes[0]
            val rowPixels = plane.rowStride / plane.pixelStride // rows may be padded
            val padded = Bitmap.createBitmap(rowPixels, image.height, Bitmap.Config.ARGB_8888)
            padded.copyPixelsFromBuffer(plane.buffer)
            val bitmap = if (rowPixels == image.width) padded else Bitmap.createBitmap(padded, 0, 0, image.width, image.height)
            if (bitmap !== padded) {
                padded.recycle()
            }

            lastImage?.recycle()
            lastImage = bitmap
            encoded.clear()
        } finally {
            image.close()
        }
    }

    /** JPEG at [quality]; lower if the image would exceed one relay message (busy screens). */
    private fun encode(bitmap: Bitmap, quality: Int): EncodedFrame {
        var q = quality
        while (true) {
            val out = ByteArrayOutputStream()
            bitmap.compress(Bitmap.CompressFormat.JPEG, q, out)
            if (out.size() <= ScreenStreamer.TARGET_JPEG_BYTES || q <= MIN_QUALITY) {
                return EncodedFrame(VideoCodec.VIDEO_CODEC_JPEG, bitmap.width, bitmap.height, out.toByteArray(), keyframe = true)
            }

            q = maxOf(MIN_QUALITY, q - 20)
        }
    }

    private fun currentSize(): CaptureSize {
        // Display.Mode reports the panel in its natural orientation; the rotation tells whether it is turned.
        val mode = display.mode
        val turned = display.rotation == Surface.ROTATION_90 || display.rotation == Surface.ROTATION_270
        val fullWidth = if (turned) mode.physicalHeight else mode.physicalWidth
        val fullHeight = if (turned) mode.physicalWidth else mode.physicalHeight
        val scale = minOf(1.0, MAX_EDGE.toDouble() / maxOf(fullWidth, fullHeight))
        val width = (fullWidth * scale).toInt() / 2 * 2 // even sizes suit every encoder
        val height = (fullHeight * scale).toInt() / 2 * 2
        return CaptureSize(fullWidth, fullHeight, maxOf(width, 2), maxOf(height, 2))
    }

    private fun newReader(size: CaptureSize) = ImageReader.newInstance(size.width, size.height, PixelFormat.RGBA_8888, 2)

    private data class CaptureSize(val fullWidth: Int, val fullHeight: Int, val width: Int, val height: Int)

    companion object {
        const val MONITOR_ID = 1
        private const val MAX_EDGE = 1600
        private const val MIN_QUALITY = 20

        /** Hardware encoders are few; more supporters than this get JPEG. */
        private const val MAX_STREAMS = 2
    }
}

/**
 * The capture if the customer allowed it, otherwise nothing: what [ScreenStreamer] sees. The stream codecs are what the
 * device can encode, also before the capture starts – the viewer negotiates its codec right when it connects.
 */
class SwitchableScreenSource : ScreenSource {
    @Volatile
    var current: ScreenSource? = null

    override fun monitors(): List<MonitorDescriptor> = current?.monitors() ?: emptyList()

    override fun capture(monitorId: Int, quality: Int): EncodedFrame? = current?.capture(monitorId, quality)

    override fun streamCodecs(): Set<VideoCodec> = if (H264Encoder.available) setOf(VideoCodec.VIDEO_CODEC_H264) else emptySet()

    override fun captureStream(monitorId: Int, streamKey: String, codec: VideoCodec, quality: Int, keyframe: Boolean): EncodedFrame? =
        current?.captureStream(monitorId, streamKey, codec, quality, keyframe)

    override fun releaseStream(streamKey: String) {
        current?.releaseStream(streamKey)
    }
}
