// SPDX-License-Identifier: AGPL-3.0-only
// Copyright (C) MK-ITSolutions and contributors

package tech.mkitsolutions.supportsuite.core

import kotlinx.coroutines.CoroutineScope
import kotlinx.coroutines.Job
import kotlinx.coroutines.runBlocking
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
        assertEquals(VideoCodec.VIDEO_CODEC_JPEG, frames().last().codec) // H.264 is not streamed yet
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

        val qualities = CopyOnWriteArrayList<Int>()
        private var counter = 0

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
