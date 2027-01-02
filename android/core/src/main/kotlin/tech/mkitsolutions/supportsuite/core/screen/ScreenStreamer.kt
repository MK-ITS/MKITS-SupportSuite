// SPDX-License-Identifier: AGPL-3.0-only
// Copyright (C) MK-ITSolutions and contributors

package tech.mkitsolutions.supportsuite.core.screen

import com.google.protobuf.ByteString
import kotlinx.coroutines.CancellationException
import kotlinx.coroutines.CoroutineScope
import kotlinx.coroutines.Job
import kotlinx.coroutines.currentCoroutineContext
import kotlinx.coroutines.delay
import kotlinx.coroutines.isActive
import kotlinx.coroutines.launch
import tech.mkitsolutions.supportsuite.core.protocol.VideoFrameParts
import tech.mkitsolutions.supportsuite.core.session.ChannelHandler
import tech.mkitsolutions.supportsuite.core.session.SessionContext
import tech.mkitsolutions.supportsuite.core.time.SteadyClock
import tech.mkitsolutions.supportsuite.protocol.v0.Monitor
import tech.mkitsolutions.supportsuite.protocol.v0.MonitorList
import tech.mkitsolutions.supportsuite.protocol.v0.SessionPayload
import tech.mkitsolutions.supportsuite.protocol.v0.VideoCodec
import tech.mkitsolutions.supportsuite.protocol.v0.VideoFrame
import java.io.Closeable
import java.security.MessageDigest
import java.util.concurrent.ConcurrentHashMap

/**
 * Streams the screen to every ready supporter with flow control (docs/protocol.md §5), like `ScreenStreamer` in the C#
 * agent core: at most [MAX_FRAMES_IN_FLIGHT] unacknowledged frames per supporter, unchanged images are not sent again
 * (but refreshed every few seconds), frame rate and quality per supporter via `QualitySettings`, screen via
 * `SelectMonitor`. Codec (ADR-0027): JPEG by default, captured once per tick and shared by all supporters with the
 * same screen and quality; a stream codec such as H.264 when the supporter's viewer accepts it and the source can
 * encode it – then every supporter has its own encoder, starting with a keyframe and again after a change.
 *
 * Capturing may only start after the customer allowed it (Android asks separately); until then the source reports no
 * screens. Call [sourceChanged] when that changes (capture started or stopped, screen rotated), so every supporter gets
 * the new screen list.
 */
class ScreenStreamer(
    private val source: ScreenSource,
    private val scope: CoroutineScope,
    private val clock: () -> Long = SteadyClock::millis,
) : ChannelHandler, Closeable {
    private val viewers = ConcurrentHashMap<String, ViewerStream>()

    @Volatile
    private var context: SessionContext? = null
    private var loop: Job? = null

    override suspend fun onViewerReady(context: SessionContext, viewerId: String) {
        val monitors = source.monitors()
        viewers[viewerId] = ViewerStream(primaryOf(monitors))
        context.send(viewerId, monitorList(monitors))
        this.context = context
        synchronized(this) {
            if (loop == null) {
                loop = scope.launch { run() }
            }
        }
    }

    override fun onViewerGone(viewerId: String) {
        val viewer = viewers.remove(viewerId)
        if (viewer != null && viewer.codec != VideoCodec.VIDEO_CODEC_JPEG) {
            source.releaseStream(viewerId)
        }
    }

    /** The first codec the viewer accepts that the source can stream; JPEG otherwise (internal for tests). */
    internal fun chooseCodec(accepted: List<VideoCodec>): VideoCodec {
        val available = source.streamCodecs()
        for (codec in accepted) {
            if (codec == VideoCodec.VIDEO_CODEC_JPEG) {
                return codec
            }

            if (codec != VideoCodec.VIDEO_CODEC_UNSPECIFIED && codec in available) {
                return codec
            }
        }

        return VideoCodec.VIDEO_CODEC_JPEG
    }

    override suspend fun handle(context: SessionContext, viewerId: String, payload: SessionPayload) {
        val viewer = viewers[viewerId] ?: return
        when (payload.bodyCase) {
            SessionPayload.BodyCase.FRAME_ACK -> viewer.acknowledge(payload.frameAck.frameSequence)
            SessionPayload.BodyCase.SELECT_MONITOR ->
                if (source.monitors().any { it.id == payload.selectMonitor.monitorId }) {
                    viewer.monitorId = payload.selectMonitor.monitorId
                    viewer.forceNextFrame()
                }
            SessionPayload.BodyCase.QUALITY_SETTINGS -> {
                val settings = payload.qualitySettings
                viewer.fps = (if (settings.maxFps == 0) DEFAULT_FPS else settings.maxFps).coerceIn(1, MAX_FPS)
                viewer.quality = if (settings.preferQuality) QUALITY_HIGH else QUALITY_NORMAL
                val codec = chooseCodec(settings.codecsList)
                if (codec != viewer.codec && viewer.codec != VideoCodec.VIDEO_CODEC_JPEG) {
                    source.releaseStream(viewerId)
                }

                viewer.codec = codec
                viewer.forceNextFrame() // a new QualitySettings also asks for a fresh image (a keyframe)
            }
            else -> Unit
        }
    }

    /**
     * The screens changed (capture allowed or stopped, rotation): every supporter gets the new list and a fresh image;
     * a supporter whose screen is gone falls back to the primary one.
     */
    suspend fun sourceChanged() {
        val target = context ?: return
        val monitors = source.monitors()
        val list = monitorList(monitors)
        for ((viewerId, viewer) in viewers) {
            if (monitors.none { it.id == viewer.monitorId }) {
                viewer.monitorId = primaryOf(monitors)
            }

            viewer.forceNextFrame()
            target.send(viewerId, list)
        }
    }

    /** One streaming step for all supporters (the loop calls it on every tick; internal for tests). */
    internal suspend fun tick(context: SessionContext) {
        val now = clock()
        val captured = HashMap<Pair<Int, Int>, EncodedFrame?>()
        for ((viewerId, viewer) in viewers) {
            if (!viewer.isDue(now) || viewer.inFlight >= MAX_FRAMES_IN_FLIGHT) {
                continue
            }

            viewer.markAttempt(now)
            val monitorId = viewer.monitorId
            val frame = if (viewer.codec != VideoCodec.VIDEO_CODEC_JPEG) {
                // Own encoder per supporter: every encoded frame must reach this supporter's decoder.
                val keyframe = viewer.takeForce()
                val encoded = source.captureStream(monitorId, viewerId, viewer.codec, viewer.quality, keyframe)
                if (encoded == null || encoded.data.size > MAX_IMAGE_BYTES) {
                    if (keyframe || encoded != null) {
                        viewer.forceNextFrame() // still owed, or the stream has a gap now
                    }

                    continue
                }

                encoded
            } else {
                val key = monitorId to viewer.quality
                val encoded = captured.getOrPut(key) { source.capture(key.first, key.second) }
                if (encoded == null || encoded.data.size > MAX_IMAGE_BYTES || !viewer.shouldSend(sha256(encoded.data), now)) {
                    continue
                }

                encoded
            }

            val video = VideoFrame.newBuilder()
                .setMonitorId(monitorId)
                .setCodec(frame.codec)
                .setKeyframe(frame.keyframe)
                .setTimestampUs(now * 1000)
                .setWidth(frame.width)
                .setHeight(frame.height)
                .setData(ByteString.copyFrom(frame.data))
                .setFrameSequence(viewer.nextSequence())
                .build()
            // A busy keyframe or a high-resolution JPEG does not fit into one relay message: send it in parts.
            for (part in VideoFrameParts.split(video)) {
                context.send(viewerId, SessionPayload.newBuilder().setVideoFrame(part).build())
            }
        }
    }

    override fun close() {
        synchronized(this) {
            loop?.cancel()
            loop = null
        }

        for ((viewerId, viewer) in viewers) {
            if (viewer.codec != VideoCodec.VIDEO_CODEC_JPEG) {
                source.releaseStream(viewerId)
            }
        }

        viewers.clear()
    }

    private suspend fun run() {
        while (currentCoroutineContext().isActive) {
            delay(1000L / MAX_FPS)
            val target = context ?: continue
            if (viewers.isEmpty()) {
                continue
            }

            try {
                tick(target)
            } catch (e: CancellationException) {
                throw e
            } catch (e: Exception) {
                // A failing capture or send (rotation, connection just lost) must not stop the stream; next tick.
            }
        }
    }

    private class ViewerStream(initialMonitor: Int) {
        @Volatile
        var monitorId = initialMonitor

        @Volatile
        var fps = DEFAULT_FPS

        @Volatile
        var quality = QUALITY_NORMAL

        @Volatile
        var codec: VideoCodec = VideoCodec.VIDEO_CODEC_JPEG

        private var sequence = 0L
        private var acknowledged = 0L
        private var lastHash: ByteArray? = null
        private var lastSent = 0L
        private var lastAttempt = Long.MIN_VALUE / 2
        private var force = true

        val inFlight: Long
            @Synchronized get() = sequence - acknowledged

        @Synchronized
        fun isDue(now: Long) = now - lastAttempt >= 1000L / fps

        @Synchronized
        fun markAttempt(now: Long) {
            lastAttempt = now
        }

        /** Unchanged images are skipped, but re-sent every few seconds (late joiners, lost frames). */
        @Synchronized
        fun shouldSend(hash: ByteArray, now: Long): Boolean {
            val previous = lastHash
            if (!force && previous != null && hash.contentEquals(previous) && now - lastSent < REFRESH_INTERVAL_MILLIS) {
                return false
            }

            force = false
            lastHash = hash
            lastSent = now
            return true
        }

        @Synchronized
        fun nextSequence(): Long = ++sequence

        /** Only acknowledgements of frames really sent count (a viewer cannot open the window by itself). */
        @Synchronized
        fun acknowledge(frameSequence: Long) {
            if (frameSequence in (acknowledged + 1)..sequence) {
                acknowledged = frameSequence
            }
        }

        @Synchronized
        fun forceNextFrame() {
            force = true
        }

        /** Whether a fresh (key)frame is owed; clears the flag. */
        @Synchronized
        fun takeForce(): Boolean {
            val owed = force
            force = false
            return owed
        }
    }

    companion object {
        const val MAX_FRAMES_IN_FLIGHT = 3
        const val DEFAULT_FPS = 10
        const val MAX_FPS = 30
        const val QUALITY_NORMAL = 60
        const val QUALITY_HIGH = 85

        /** Largest image sent (in parts, [VideoFrameParts]); a larger one is skipped. */
        const val MAX_IMAGE_BYTES = VideoFrameParts.MAX_PART_SIZE * VideoFrameParts.MAX_PARTS

        /** JPEG size a source aims for (lower quality on busy screens): one relay message, less bandwidth. */
        const val TARGET_JPEG_BYTES = 900 * 1024

        private const val REFRESH_INTERVAL_MILLIS = 2_000L

        private fun primaryOf(monitors: List<MonitorDescriptor>): Int =
            (monitors.firstOrNull { it.primary } ?: monitors.firstOrNull())?.id ?: 0

        private fun monitorList(monitors: List<MonitorDescriptor>): SessionPayload {
            val list = MonitorList.newBuilder()
            for (m in monitors) {
                list.addMonitors(Monitor.newBuilder().setId(m.id).setName(m.name).setWidth(m.width).setHeight(m.height).setPrimary(m.primary))
            }

            return SessionPayload.newBuilder().setMonitorList(list).build()
        }

        private fun sha256(data: ByteArray): ByteArray = MessageDigest.getInstance("SHA-256").digest(data)
    }
}
