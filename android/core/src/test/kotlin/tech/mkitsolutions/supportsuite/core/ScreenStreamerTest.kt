// SPDX-License-Identifier: AGPL-3.0-only
// Copyright (C) MK-ITSolutions and contributors

package tech.mkitsolutions.supportsuite.core

import kotlinx.coroutines.CoroutineScope
import kotlinx.coroutines.Job
import kotlinx.coroutines.runBlocking
import tech.mkitsolutions.supportsuite.core.protocol.VideoFrameParts
import tech.mkitsolutions.supportsuite.core.screen.EncodedFrame
import tech.mkitsolutions.supportsuite.core.screen.MonitorDescriptor
import tech.mkitsolutions.supportsuite.core.screen.ScreenSource
import tech.mkitsolutions.supportsuite.core.screen.ScreenStreamer
import tech.mkitsolutions.supportsuite.core.session.SessionContext
import tech.mkitsolutions.supportsuite.protocol.v0.FrameAck
import tech.mkitsolutions.supportsuite.protocol.v0.QualitySettings
import tech.mkitsolutions.supportsuite.protocol.v0.SelectMonitor
import tech.mkitsolutions.supportsuite.protocol.v0.SessionPayload
import tech.mkitsolutions.supportsuite.protocol.v0.VideoCodec
import java.util.concurrent.CopyOnWriteArrayList
import kotlin.test.BeforeTest
import kotlin.test.Test
import kotlin.test.assertEquals
import kotlin.test.assertTrue

class ScreenStreamerTest {
    private val viewer = "viewer-1"
    private var now = 0L
    private lateinit var source: FakeSource
    private lateinit var context: RecordingContext
    private lateinit var streamer: ScreenStreamer

    // TestNG shares one instance between the tests: fresh state for each.
    @BeforeTest
    fun setUp() {
        now = 1_000_000L
        source = FakeSource()
        context = RecordingContext()
        // A cancelled scope: the background loop never runs, the tests drive tick() themselves.
        streamer = ScreenStreamer(source, CoroutineScope(Job().apply { cancel() })) { now }
    }

    @Test
    fun viewerReady_sendsTheMonitorList() = runBlocking {
        streamer.onViewerReady(context, viewer)

        val list = context.sent.single().second.monitorList.monitorsList
        assertEquals(listOf(1), list.map { it.id })
        assertEquals(1080, list[0].width)
        assertTrue(list[0].primary)
    }

    @Test
    fun tick_sendsAJpegFrameOfThePrimaryScreen() = runBlocking {
        streamer.onViewerReady(context, viewer)
        streamer.tick(context)

        val frame = frames().single()
        assertEquals(1, frame.monitorId)
        assertEquals(VideoCodec.VIDEO_CODEC_JPEG, frame.codec)
        assertEquals(1L, frame.frameSequence)
        assertEquals(now * 1000, frame.timestampUs)
        assertEquals(ScreenStreamer.QUALITY_NORMAL, source.qualities.single())
    }

    @Test
    fun atMostThreeFramesInFlight_untilAcknowledged() = runBlocking {
        streamer.onViewerReady(context, viewer)
        repeat(5) { step() }
        assertEquals(listOf(1L, 2L, 3L), frames().map { it.frameSequence })

        streamer.handle(context, viewer, ack(2))
        repeat(3) { step() }
        assertEquals(listOf(1L, 2L, 3L, 4L, 5L), frames().map { it.frameSequence })
    }

    @Test
    fun acknowledgingFramesNeverSent_doesNotOpenTheWindow() = runBlocking {
        streamer.onViewerReady(context, viewer)
        repeat(3) { step() }
        streamer.handle(context, viewer, ack(1000))
        step()

        assertEquals(3, frames().size)
    }

    @Test
    fun unchangedImage_isOnlyRefreshedEveryFewSeconds() = runBlocking {
        source.changing = false
        streamer.onViewerReady(context, viewer)
        streamer.tick(context)
        streamer.handle(context, viewer, ack(1))
        repeat(5) {
            now += 200
            streamer.tick(context)
        }
        assertEquals(1, frames().size)

        now += 1_000 // 2 s after the last image
        streamer.tick(context)
        assertEquals(2, frames().size)
    }

    @Test
    fun qualitySettings_setFrameRateAndQuality_andAskForAFreshImage() = runBlocking {
        source.changing = false
        streamer.onViewerReady(context, viewer)
        streamer.tick(context)
        streamer.handle(context, viewer, ack(1))
        val settings = QualitySettings.newBuilder().setMaxFps(2).setPreferQuality(true).addCodecs(VideoCodec.VIDEO_CODEC_H264)
        streamer.handle(context, viewer, SessionPayload.newBuilder().setQualitySettings(settings).build())

        now += 100 // 2 fps: not due yet
        streamer.tick(context)
        assertEquals(1, frames().size)

        now += 400
        streamer.tick(context)
        assertEquals(2, frames().size) // unchanged, but asked for
        assertEquals(VideoCodec.VIDEO_CODEC_JPEG, frames().last().codec) // this source offers no stream codec
        assertEquals(ScreenStreamer.QUALITY_HIGH, source.qualities.last())
    }

    @Test
    fun unknownScreen_isIgnored_andAScreenThatDisappears_fallsBackToThePrimary() = runBlocking {
        source.monitors = listOf(MonitorDescriptor(1, "1", 1080, 2400, true), MonitorDescriptor(2, "2", 800, 600, false))
        streamer.onViewerReady(context, viewer)
        streamer.handle(context, viewer, SessionPayload.newBuilder().setSelectMonitor(SelectMonitor.newBuilder().setMonitorId(7)).build())
        step()
        assertEquals(1, frames().last().monitorId)

        streamer.handle(context, viewer, SessionPayload.newBuilder().setSelectMonitor(SelectMonitor.newBuilder().setMonitorId(2)).build())
        step()
        assertEquals(2, frames().last().monitorId)

        source.monitors = listOf(MonitorDescriptor(1, "1", 2400, 1080, true)) // e.g. rotated, the other one gone
        streamer.sourceChanged()
        assertEquals(2400, context.sent.last().second.monitorList.monitorsList.single().width)
        streamer.handle(context, viewer, ack(2))
        step()
        assertEquals(1, frames().last().monitorId)
    }

    @Test
    fun noScreenYet_sendsNothing_untilTheSourceChanges() = runBlocking {
        source.monitors = emptyList()
        streamer.onViewerReady(context, viewer)
        assertEquals(0, context.sent.single().second.monitorList.monitorsCount)
        step()
        assertEquals(0, frames().size)

        source.monitors = listOf(MonitorDescriptor(1, "1", 1080, 2400, true))
        streamer.sourceChanged()
        step()
        assertEquals(1, frames().single().monitorId)
    }

    @Test
    fun largeImage_isSentInParts() = runBlocking {
        source.size = 2 * VideoFrameParts.MAX_PART_SIZE + 10
        streamer.onViewerReady(context, viewer)
        step()

        val parts = frames()
        assertEquals(listOf(0, 1, 2), parts.map { it.part })
        assertTrue(parts.all { it.partCount == 3 && it.frameSequence == parts[0].frameSequence })
        assertEquals(source.size, parts.sumOf { it.data.size() })
    }

    @Test
    fun oversizedImage_isNotSent() = runBlocking {
        source.size = ScreenStreamer.MAX_IMAGE_BYTES + 1
        streamer.onViewerReady(context, viewer)
        step()

        assertEquals(0, frames().size)
    }

    @Test
    fun goneViewer_getsNoMoreFrames() = runBlocking {
        streamer.onViewerReady(context, viewer)
        streamer.onViewerGone(viewer)
        step()

        assertEquals(0, frames().size)
    }

    @Test
    fun h264_whenViewerAndSourceSupportIt_usesOwnStreamStartingWithAKeyframe() = runBlocking {
        source.streamCodecs = setOf(VideoCodec.VIDEO_CODEC_H264)
        streamer.onViewerReady(context, viewer)
        streamer.handle(context, viewer, quality(VideoCodec.VIDEO_CODEC_H264, VideoCodec.VIDEO_CODEC_JPEG))
        source.changing = false // streams are not deduplicated: every due tick encodes a frame
        repeat(3) { step() }

        assertEquals(listOf(VideoCodec.VIDEO_CODEC_H264, VideoCodec.VIDEO_CODEC_H264, VideoCodec.VIDEO_CODEC_H264), frames().map { it.codec })
        assertEquals(listOf(viewer to true, viewer to false, viewer to false), source.streamRequests)
        assertEquals(listOf(1L, 2L, 3L), frames().map { it.frameSequence })
    }

    @Test
    fun h264_notOfferedBySource_fallsBackToJpeg() = runBlocking {
        streamer.onViewerReady(context, viewer)
        streamer.handle(context, viewer, quality(VideoCodec.VIDEO_CODEC_H264))
        step()

        assertEquals(VideoCodec.VIDEO_CODEC_JPEG, frames().single().codec)
        assertTrue(source.streamRequests.isEmpty())
    }

    @Test
    fun jpegListedFirst_winsOverH264() = runBlocking {
        source.streamCodecs = setOf(VideoCodec.VIDEO_CODEC_H264)
        streamer.onViewerReady(context, viewer)
        streamer.handle(context, viewer, quality(VideoCodec.VIDEO_CODEC_JPEG, VideoCodec.VIDEO_CODEC_H264))
        step()

        assertEquals(VideoCodec.VIDEO_CODEC_JPEG, frames().single().codec)
    }

    @Test
    fun failedKeyframe_isStillOwed_andAnOversizedFrameForcesTheNextKeyframe() = runBlocking {
        source.streamCodecs = setOf(VideoCodec.VIDEO_CODEC_H264)
        streamer.onViewerReady(context, viewer)
        streamer.handle(context, viewer, quality(VideoCodec.VIDEO_CODEC_H264))
        source.streamFails = true
        step()
        source.streamFails = false
        step()
        source.size = ScreenStreamer.MAX_IMAGE_BYTES + 1
        step()
        source.size = 16
        step()

        assertEquals(listOf(true, true, false, true), source.streamRequests.map { it.second })
        assertEquals(listOf(true, true), frames().map { it.keyframe }) // steps 2 and 4; step 3 was too large
    }

    @Test
    fun streams_areReleased_whenTheCodecChanges_theViewerLeaves_orTheStreamerCloses() = runBlocking {
        source.streamCodecs = setOf(VideoCodec.VIDEO_CODEC_H264)
        streamer.onViewerReady(context, viewer)
        streamer.onViewerReady(context, "viewer-2")
        streamer.onViewerReady(context, "viewer-3")
        for (id in listOf(viewer, "viewer-2", "viewer-3")) {
            streamer.handle(context, id, quality(VideoCodec.VIDEO_CODEC_H264))
        }

        streamer.handle(context, viewer, quality(VideoCodec.VIDEO_CODEC_JPEG))
        streamer.onViewerGone("viewer-2")
        streamer.close()

        assertEquals(listOf(viewer, "viewer-2", "viewer-3"), source.released)
    }

    private fun quality(vararg codecs: VideoCodec) =
        SessionPayload.newBuilder().setQualitySettings(QualitySettings.newBuilder().addAllCodecs(codecs.toList())).build()

    private suspend fun step() {
        now += 1_000
        streamer.tick(context)
    }

    private fun frames() = context.sent.filter { it.second.hasVideoFrame() }.map { it.second.videoFrame }

    private fun ack(sequence: Long) = SessionPayload.newBuilder().setFrameAck(FrameAck.newBuilder().setFrameSequence(sequence)).build()

    private class FakeSource : ScreenSource {
        @Volatile
        var monitors = listOf(MonitorDescriptor(1, "Display", 1080, 2400, true))

        @Volatile
        var changing = true

        @Volatile
        var size = 16

        @Volatile
        var streamCodecs: Set<VideoCodec> = emptySet()

        @Volatile
        var streamFails = false

        val qualities = CopyOnWriteArrayList<Int>()
        val streamRequests = CopyOnWriteArrayList<Pair<String, Boolean>>()
        val released = CopyOnWriteArrayList<String>()
        private var counter = 0

        override fun streamCodecs(): Set<VideoCodec> = streamCodecs

        override fun captureStream(monitorId: Int, streamKey: String, codec: VideoCodec, quality: Int, keyframe: Boolean): EncodedFrame? {
            streamRequests.add(streamKey to keyframe)
            val monitor = monitors.firstOrNull { it.id == monitorId }
            if (streamFails || monitor == null) {
                return null
            }

            return EncodedFrame(codec, monitor.width, monitor.height, ByteArray(size), keyframe)
        }

        override fun releaseStream(streamKey: String) {
            released.add(streamKey)
        }

        override fun monitors(): List<MonitorDescriptor> = monitors

        override fun capture(monitorId: Int, quality: Int): EncodedFrame? {
            val monitor = monitors.firstOrNull { it.id == monitorId } ?: return null
            qualities.add(quality)
            if (changing) {
                counter++
            }

            val data = ByteArray(size).also { it[0] = counter.toByte() }
            return EncodedFrame(VideoCodec.VIDEO_CODEC_JPEG, monitor.width, monitor.height, data, keyframe = true)
        }
    }

    private class RecordingContext : SessionContext {
        val sent = CopyOnWriteArrayList<Pair<String?, SessionPayload>>()

        override suspend fun send(viewerId: String?, payload: SessionPayload) {
            sent.add(viewerId to payload)
        }
    }
}
