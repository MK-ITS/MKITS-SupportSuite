// SPDX-License-Identifier: AGPL-3.0-only
// Copyright (C) MK-ITSolutions and contributors

package tech.mkitsolutions.supportsuite.core

import com.google.protobuf.ByteString
import kotlinx.coroutines.CoroutineScope
import kotlinx.coroutines.Dispatchers
import kotlinx.coroutines.async
import kotlinx.coroutines.awaitCancellation
import kotlinx.coroutines.delay
import kotlinx.coroutines.runBlocking
import kotlinx.coroutines.yield
import tech.mkitsolutions.supportsuite.core.clipboard.ClipboardHandler
import tech.mkitsolutions.supportsuite.core.files.FileTransferHandler
import tech.mkitsolutions.supportsuite.core.files.FileTransferUi
import tech.mkitsolutions.supportsuite.core.files.IncomingFile
import tech.mkitsolutions.supportsuite.core.files.OutgoingFile
import tech.mkitsolutions.supportsuite.core.files.TransferFiles
import tech.mkitsolutions.supportsuite.core.session.SessionContext
import tech.mkitsolutions.supportsuite.protocol.v0.ClipboardText
import tech.mkitsolutions.supportsuite.protocol.v0.FileAck
import tech.mkitsolutions.supportsuite.protocol.v0.FileCancel
import tech.mkitsolutions.supportsuite.protocol.v0.FileChunk
import tech.mkitsolutions.supportsuite.protocol.v0.FileComplete
import tech.mkitsolutions.supportsuite.protocol.v0.FileDecision
import tech.mkitsolutions.supportsuite.protocol.v0.FileOffer
import tech.mkitsolutions.supportsuite.protocol.v0.SessionPayload
import java.io.ByteArrayInputStream
import java.io.ByteArrayOutputStream
import java.security.MessageDigest
import java.util.concurrent.CopyOnWriteArrayList
import kotlin.test.BeforeTest
import kotlin.test.Test
import kotlin.test.assertContentEquals
import kotlin.test.assertEquals
import kotlin.test.assertFalse
import kotlin.test.assertTrue

class FileTransferHandlerTest {
    private val viewer = "viewer-1"
    private lateinit var ui: FakeUi
    private lateinit var context: FakeContext
    private lateinit var handler: FileTransferHandler

    // TestNG shares one instance between the tests: fresh state for each.
    @BeforeTest
    fun setUp() {
        ui = FakeUi()
        context = FakeContext()
        // Unconfined: an offer is handled right away unless the question really waits.
        handler = FileTransferHandler(ui, CoroutineScope(Dispatchers.Unconfined), decisionTimeoutMillis = 100)
        // The supporter's side confirms every file it received completely (FileAck{saved}).
        context.afterSend = { viewerId, payload ->
            if (payload.hasFileComplete()) {
                val saved = FileAck.newBuilder().setTransferId(payload.fileComplete.transferId).setReceived(0).setSaved(true)
                handler.handle(context, viewerId!!, SessionPayload.newBuilder().setFileAck(saved).build())
            }
        }
    }

    @Test
    fun sanitizeFileName_removesPathsAndDangerousCharacters() {
        assertEquals("passwd", TransferFiles.sanitizeFileName("../../etc/passwd"))
        assertEquals("evil.exe", TransferFiles.sanitizeFileName("C:\\Windows\\evil.exe"))
        assertEquals("a_b_.txt", TransferFiles.sanitizeFileName("a<b>.txt"))
        assertEquals("x_y", TransferFiles.sanitizeFileName("x\u0001y"))
        assertEquals("invoice_fdp.exe", TransferFiles.sanitizeFileName("invoice\u202Efdp.exe")) // would show as "invoiceexe.pdf"
        assertEquals("a_b.txt", TransferFiles.sanitizeFileName("a\uDB40\uDC01b.txt")) // U+E0001, outside the BMP
        assertEquals("\uD83D\uDE00.txt", TransferFiles.sanitizeFileName("\uD83D\uDE00.txt")) // an emoji stays
        assertEquals("_con.txt", TransferFiles.sanitizeFileName("con.txt"))
        assertEquals("file", TransferFiles.sanitizeFileName("..."))
        assertEquals("file", TransferFiles.sanitizeFileName(null))
        assertEquals("name", TransferFiles.sanitizeFileName("name. . "))
        val long = TransferFiles.sanitizeFileName("a".repeat(300) + ".pdf")
        assertEquals(200, long.length)
        assertTrue(long.endsWith(".pdf"))
        val chinese = TransferFiles.sanitizeFileName("\u6587".repeat(100) + ".pdf") // 3 bytes each
        assertEquals("\u6587".repeat(65) + ".pdf", chinese)
        assertEquals("_CON .txt", TransferFiles.sanitizeFileName("CON .txt"))
    }

    @Test
    fun transferIds_areOpaqueTokens() {
        assertTrue(TransferFiles.isValidTransferId("abc-DEF_123"))
        assertFalse(TransferFiles.isValidTransferId(""))
        assertFalse(TransferFiles.isValidTransferId("../x"))
        assertFalse(TransferFiles.isValidTransferId("a".repeat(65)))
    }

    @Test
    fun acceptedFile_isStoredAndVerifiedBeforeItBecomesVisible() = runBlocking {
        val content = ByteArray(100_000) { (it % 251).toByte() }
        offer("t1", "report.pdf", content.size.toLong())
        assertEquals(listOf("report.pdf" to 100_000L), ui.asked)
        assertTrue(decision("t1"))

        chunk("t1", 0, content.copyOfRange(0, 65_536))
        chunk("t1", 65_536, content.copyOfRange(65_536, content.size))
        assertTrue(ui.files.single().committed == null) // not visible before the checksum
        complete("t1", sha256(content))

        assertEquals(listOf("report.pdf"), ui.received)
        assertContentEquals(content, ui.files.single().data.toByteArray())
        assertTrue(ui.files.single().committed == true)
        // the supporter's side learns that the file arrived intact
        val saved = context.sent.last().second
        assertTrue(saved.hasFileAck() && saved.fileAck.saved)
        assertEquals("t1" to 100_000L, saved.fileAck.transferId to saved.fileAck.received)
    }

    @Test
    fun acceptedFile_thatCannotBeCommitted_isCancelledWithReasonIo() = runBlocking {
        ui.failCommit = true
        offer("t1", "report.pdf", 1)
        chunk("t1", 0, byteArrayOf(7))
        complete("t1", sha256(byteArrayOf(7)))

        assertEquals(listOf("report.pdf" to "io"), ui.failed.toList())
        assertEquals(listOf("io"), cancels().map { it.reason })
        assertTrue(context.sent.none { it.second.hasFileAck() && it.second.fileAck.saved })
    }

    @Test
    fun sendFile_supporterCannotSaveTheFile_fails() = runBlocking {
        context.recipients = listOf(viewer)
        handler.onViewerReady(context, viewer)
        // Sent completely, but the supporter's disk filled up on the last write.
        context.afterSend = { viewerId, payload ->
            if (payload.hasFileComplete()) {
                handler.handle(context, viewerId!!, SessionPayload.newBuilder().setFileCancel(FileCancel.newBuilder().setTransferId(payload.fileComplete.transferId).setReason("io")).build())
            }
        }
        val sending = async { handler.sendFile(OutgoingFile("setup.apk", 1) { ByteArrayInputStream(byteArrayOf(1)) }) }
        yield()
        accept(viewer)

        assertFalse(sending.await())
        assertEquals(listOf("setup.apk" to "io"), ui.failed.toList())
    }

    @Test
    fun sendFile_supporterNeverConfirms_countsAsSentAfterTheSaveTimeout() = runBlocking {
        handler = FileTransferHandler(ui, CoroutineScope(Dispatchers.Unconfined), decisionTimeoutMillis = 100, saveTimeoutMillis = 50)
        context.afterSend = { _, _ -> } // a viewer before protocol 0.8
        context.recipients = listOf(viewer)
        handler.onViewerReady(context, viewer)
        val sending = async { handler.sendFile(OutgoingFile("a.txt", 1) { ByteArrayInputStream(byteArrayOf(1)) }) }
        yield()
        accept(viewer)

        assertTrue(sending.await())
        assertTrue(ui.failed.isEmpty())
    }

    @Test
    fun storedChunks_areAcknowledged() = runBlocking {
        offer("t1", "a.bin", 10)
        chunk("t1", 0, ByteArray(4))
        chunk("t1", 4, ByteArray(6))

        assertEquals(listOf("t1" to 4L, "t1" to 10L), context.sent.filter { it.second.hasFileAck() }.map { it.second.fileAck.transferId to it.second.fileAck.received })
    }

    @Test
    fun sendFile_keepsAtMostTheAckWindowUnacknowledged() = runBlocking {
        context.recipients = listOf(viewer)
        handler.onViewerReady(context, viewer)
        val windowChunks = (TransferFiles.ACK_WINDOW / TransferFiles.CHUNK_SIZE).toInt()
        val content = ByteArray((windowChunks + 2) * TransferFiles.CHUNK_SIZE)
        val sending = async(Dispatchers.Default) { handler.sendFile(OutgoingFile("big.bin", content.size.toLong()) { ByteArrayInputStream(content) }) }
        val transferId = waitFor { context.sent.firstOrNull { it.second.hasFileOffer() } }.second.fileOffer.transferId
        accept(viewer)

        waitUntil { chunks() >= windowChunks }
        delay(100)
        assertEquals(windowChunks, chunks()) // the window is full: waits for the supporter
        assertFalse(sending.isCompleted)

        ack(transferId, TransferFiles.CHUNK_SIZE.toLong()) // one chunk stored: one more may go
        waitUntil { chunks() >= windowChunks + 1 }
        delay(100)
        assertEquals(windowChunks + 1, chunks())

        ack(transferId, content.size.toLong())
        assertTrue(sending.await())
        assertEquals(windowChunks + 2, chunks())
    }

    @Test
    fun sendFile_supporterStopsAcknowledging_timesOutAndCancels() = runBlocking {
        handler = FileTransferHandler(ui, CoroutineScope(Dispatchers.Unconfined), decisionTimeoutMillis = 100, ackTimeoutMillis = 50)
        context.recipients = listOf(viewer)
        handler.onViewerReady(context, viewer)
        val content = ByteArray((TransferFiles.ACK_WINDOW + TransferFiles.CHUNK_SIZE).toInt())
        val sending = async(Dispatchers.Default) { handler.sendFile(OutgoingFile("big.bin", content.size.toLong()) { ByteArrayInputStream(content) }) }
        waitFor { context.sent.firstOrNull { it.second.hasFileOffer() } }
        accept(viewer)

        assertFalse(sending.await())
        assertEquals(listOf("big.bin" to "timeout"), ui.failed.toList())
        assertEquals(listOf("timeout"), cancels().map { it.reason })
        assertTrue(context.sent.none { it.second.hasFileComplete() })
    }

    @Test
    fun declinedFile_isNotStored() = runBlocking {
        ui.answer = false
        offer("t1", "a.txt", 3)

        assertFalse(decision("t1"))
        assertTrue(ui.files.isEmpty())
    }

    @Test
    fun badOffers_areDeclinedWithoutAsking() = runBlocking {
        offer("../x", "a.txt", 3)
        offer("t2", "big.iso", TransferFiles.MAX_FILE_SIZE + 1)

        assertTrue(ui.asked.isEmpty())
        assertFalse(decision("../x"))
        assertFalse(decision("t2"))
    }

    @Test
    fun atMostThreeIncomingAtOnce() = runBlocking {
        for (i in 1..4) {
            offer("t$i", "f$i", 10)
        }

        assertEquals(listOf(true, true, true), (1..3).map { decision("t$it") })
        assertEquals(listOf("t4" to "busy"), cancels().map { it.transferId to it.reason }) // not "declined": nobody was asked
    }

    @Test
    fun chunkOutOfOrderOrBeyondTheSize_cancelsAndDiscards() = runBlocking {
        offer("t1", "a.bin", 10)
        chunk("t1", 5, ByteArray(5))
        offer("t2", "b.bin", 10)
        chunk("t2", 0, ByteArray(11))

        assertEquals(listOf("invalid_chunk", "invalid_chunk"), cancels().map { it.reason })
        assertTrue(ui.files.all { it.committed == false })
        assertEquals(listOf("a.bin" to "invalid_chunk", "b.bin" to "invalid_chunk"), ui.failed)
    }

    @Test
    fun storageError_cancelsWithReasonIo() = runBlocking {
        offer("t1", "a.bin", 3)
        ui.files.single().failWrites = true
        chunk("t1", 0, byteArrayOf(1, 2, 3))

        assertEquals("io", cancels().single().reason)
        assertEquals(listOf("a.bin" to "io"), ui.failed)
        assertTrue(ui.files.single().committed == false)
    }

    @Test
    fun wrongChecksum_cancelsAndDiscards() = runBlocking {
        offer("t1", "a.bin", 3)
        chunk("t1", 0, byteArrayOf(1, 2, 3))
        complete("t1", sha256(byteArrayOf(1, 2, 4)))

        assertEquals("checksum", cancels().single().reason)
        assertTrue(ui.files.single().committed == false)
        assertTrue(ui.received.isEmpty())
    }

    @Test
    fun supporterLeaving_discardsItsUnfinishedFiles() = runBlocking {
        offer("t1", "a.bin", 3)
        handler.onViewerGone(viewer)
        chunk("t1", 0, byteArrayOf(1, 2, 3))

        assertTrue(ui.files.single().committed == false)
    }

    @Test
    fun unansweredQuestion_countsAsNo() = runBlocking {
        ui.waitForever = true
        offer("t1", "a.bin", 3)
        delay(400)

        assertFalse(decision("t1"))
        assertTrue(ui.files.isEmpty())
    }

    @Test
    fun supporterWithdrawsTheOffer_whileAsked_noDecisionAndNoFile() = runBlocking {
        ui.waitForever = true
        offer("t1", "a.bin", 3)
        handler.handle(context, viewer, SessionPayload.newBuilder().setFileCancel(FileCancel.newBuilder().setTransferId("t1").setReason("cancelled")).build())
        waitUntil { ui.failed.contains("a.bin" to "cancelled") }

        assertTrue(context.sent.none { it.second.hasFileDecision() })
        assertTrue(ui.files.isEmpty())
        // The place is free again: a new offer is asked about.
        ui.waitForever = false
        offer("t2", "b.bin", 3)
        assertTrue(decision("t2"))
    }

    @Test
    fun supporterLeaves_whileAsked_noDecisionAndNoFile() = runBlocking {
        ui.waitForever = true
        offer("t1", "a.bin", 3)
        handler.onViewerGone(viewer)
        waitUntil { ui.failed.contains("a.bin" to "cancelled") }

        assertTrue(context.sent.none { it.second.hasFileDecision() })
        assertTrue(ui.files.isEmpty())
    }

    @Test
    fun sameOfferTwice_whileAsked_isAskedOnlyOnce() = runBlocking {
        ui.waitForever = true
        offer("t1", "a.bin", 3)
        offer("t1", "a.bin", 3)

        assertFalse(decision("t1"))
        assertEquals(1, ui.asked.size)
        handler.onViewerGone(viewer)
    }

    @Test
    fun theQuestionEnds_beforeTheSenderStopsWaiting() {
        assertEquals(FileTransferHandler.QUESTION_TIMEOUT_MILLIS, FileTransferHandler.questionTimeoutFor(FileTransferHandler.DECISION_TIMEOUT_MILLIS))
        assertTrue(FileTransferHandler.questionTimeoutFor(100) in 1 until 100)
    }

    @Test
    fun sendFile_goesOnlyToSupportersWhoAccept() = runBlocking {
        context.recipients = listOf("v1", "v2")
        handler.onViewerReady(context, "v1")
        val content = ByteArray(70_000) { it.toByte() }
        val sending = async { handler.sendFile(OutgoingFile("../photo.jpg", content.size.toLong()) { ByteArrayInputStream(content) }) }
        yield()

        val offers = context.sent.filter { it.second.hasFileOffer() }
        assertEquals(listOf("v1", "v2"), offers.map { it.first })
        assertEquals("photo.jpg", offers[0].second.fileOffer.name)
        val transferId = offers[0].second.fileOffer.transferId
        handler.handle(context, "v2", SessionPayload.newBuilder().setFileDecision(FileDecision.newBuilder().setTransferId(transferId).setAccepted(false)).build())
        handler.handle(context, "v1", SessionPayload.newBuilder().setFileDecision(FileDecision.newBuilder().setTransferId(transferId).setAccepted(true)).build())

        assertTrue(sending.await())
        val chunks = context.sent.filter { it.second.hasFileChunk() }
        assertEquals(setOf("v1"), chunks.map { it.first }.toSet())
        assertEquals(listOf(0L, 65_536L), chunks.map { it.second.fileChunk.offset })
        assertContentEquals(sha256(content), context.sent.single { it.second.hasFileComplete() }.second.fileComplete.sha256.toByteArray())
    }

    @Test
    fun sendFile_oneSupporterDoesNotAnswer_theOtherGetsTheFileAtOnce() = runBlocking {
        context.recipients = listOf("v1", "v2")
        handler.onViewerReady(context, "v1")
        val sending = async { handler.sendFile(OutgoingFile("a.txt", 1) { ByteArrayInputStream(byteArrayOf(1)) }) }
        yield()
        accept("v2")
        waitUntil { context.sent.any { it.first == "v2" && it.second.hasFileComplete() } }
        assertFalse(sending.isCompleted) // v1 may still accept

        handler.onViewerGone("v1")
        assertTrue(sending.await())
        assertTrue(ui.failed.isEmpty())
    }

    @Test
    fun sendFile_stopsWhenTheSupporterCancelsAfterAccepting() = runBlocking {
        context.recipients = listOf(viewer)
        handler.onViewerReady(context, viewer)
        // The supporter's storage fails as soon as the first chunk arrives.
        context.afterSend = { viewerId, payload ->
            if (payload.hasFileChunk() && payload.fileChunk.offset == 0L) {
                handler.handle(context, viewerId!!, SessionPayload.newBuilder().setFileCancel(FileCancel.newBuilder().setTransferId(payload.fileChunk.transferId).setReason("io")).build())
            }
        }
        val content = ByteArray(TransferFiles.CHUNK_SIZE * 4)
        val sending = async { handler.sendFile(OutgoingFile("big.bin", content.size.toLong()) { ByteArrayInputStream(content) }) }
        yield()
        accept(viewer)

        assertFalse(sending.await())
        assertEquals(1, context.sent.count { it.second.hasFileChunk() })
        assertTrue(context.sent.none { it.second.hasFileComplete() })
        assertEquals(listOf("big.bin" to "io"), ui.failed.toList())
    }

    @Test
    fun sendFile_stopsWhenTheSupporterLeaves() = runBlocking {
        context.recipients = listOf(viewer)
        handler.onViewerReady(context, viewer)
        context.afterSend = { _, payload ->
            if (payload.hasFileChunk() && payload.fileChunk.offset == 0L) {
                handler.onViewerGone(viewer)
            }
        }
        val content = ByteArray(TransferFiles.CHUNK_SIZE * 4)
        val sending = async { handler.sendFile(OutgoingFile("big.bin", content.size.toLong()) { ByteArrayInputStream(content) }) }
        yield()
        accept(viewer)

        assertFalse(sending.await())
        assertEquals(1, context.sent.count { it.second.hasFileChunk() })
        assertEquals(listOf("big.bin" to "connection"), ui.failed.toList())
    }

    @Test
    fun sendFile_unreadableFile_cancelsWithReasonIo() = runBlocking {
        context.recipients = listOf(viewer)
        handler.onViewerReady(context, viewer)
        val sending = async { handler.sendFile(OutgoingFile("gone.txt", 10) { throw java.io.FileNotFoundException("gone") }) }
        yield()
        accept(viewer)

        assertFalse(sending.await())
        assertEquals(listOf("io"), cancels().map { it.reason })
        assertEquals(listOf("gone.txt" to "io"), ui.failed.toList())
    }

    @Test
    fun sendFile_withoutAnySupporterAllowed_returnsFalse() = runBlocking {
        handler.onViewerReady(context, viewer)
        assertFalse(handler.sendFile(OutgoingFile("a.txt", 1) { ByteArrayInputStream(byteArrayOf(1)) }))
        assertTrue(context.sent.isEmpty())
    }

    @Test
    fun clipboard_textFromSupporterIsSet_andSentOnlyOnRequest() = runBlocking {
        val set = mutableListOf<String>()
        val clipboard = ClipboardHandler { set += it }
        clipboard.handle(context, viewer, SessionPayload.newBuilder().setClipboardText(ClipboardText.newBuilder().setText("hello")).build())
        clipboard.handle(context, viewer, SessionPayload.newBuilder().setClipboardText(ClipboardText.newBuilder().setText("x".repeat(ClipboardHandler.MAX_TEXT_LENGTH + 1))).build())
        assertEquals(listOf("hello"), set)
        assertTrue(context.sent.isEmpty()) // nothing goes back by itself

        assertFalse(clipboard.send("mine")) // no supporter may use the clipboard
        context.recipients = listOf(viewer)
        assertTrue(clipboard.send("mine"))
        assertEquals(null to "mine", context.sent.single().let { it.first to it.second.clipboardText.text })
    }

    private suspend fun offer(id: String, name: String, size: Long) =
        handler.handle(context, viewer, SessionPayload.newBuilder().setFileOffer(FileOffer.newBuilder().setTransferId(id).setName(name).setSize(size)).build())

    private suspend fun chunk(id: String, offset: Long, data: ByteArray) =
        handler.handle(context, viewer, SessionPayload.newBuilder().setFileChunk(FileChunk.newBuilder().setTransferId(id).setOffset(offset).setData(ByteString.copyFrom(data))).build())

    private suspend fun complete(id: String, sha: ByteArray) =
        handler.handle(context, viewer, SessionPayload.newBuilder().setFileComplete(FileComplete.newBuilder().setTransferId(id).setSha256(ByteString.copyFrom(sha))).build())

    private fun chunks() = context.sent.count { it.second.hasFileChunk() }

    private suspend fun ack(transferId: String, received: Long) =
        handler.handle(context, viewer, SessionPayload.newBuilder().setFileAck(FileAck.newBuilder().setTransferId(transferId).setReceived(received)).build())

    private suspend fun <T : Any> waitFor(probe: () -> T?): T {
        repeat(500) {
            probe()?.let { return it }
            delay(10)
        }
        error("condition not reached")
    }

    private suspend fun waitUntil(condition: () -> Boolean) {
        waitFor { if (condition()) Unit else null }
    }

    private suspend fun accept(viewerId: String) {
        val transferId = context.sent.first { it.second.hasFileOffer() }.second.fileOffer.transferId
        handler.handle(context, viewerId, SessionPayload.newBuilder().setFileDecision(FileDecision.newBuilder().setTransferId(transferId).setAccepted(true)).build())
    }

    private fun decision(id: String): Boolean = context.sent.single { it.second.hasFileDecision() && it.second.fileDecision.transferId == id }.second.fileDecision.accepted

    private fun cancels(): List<FileCancel> = context.sent.filter { it.second.hasFileCancel() }.map { it.second.fileCancel }

    private fun sha256(data: ByteArray): ByteArray = MessageDigest.getInstance("SHA-256").digest(data)

    private class StoredFile(val name: String) : IncomingFile {
        val data = ByteArrayOutputStream()

        /** null: still being written, true: visible, false: discarded. */
        var committed: Boolean? = null

        @Volatile
        var failWrites = false

        override fun write(data: ByteArray) {
            if (failWrites) {
                throw java.io.IOException("disk full")
            }

            this.data.write(data)
        }

        @Volatile
        var failCommit = false

        override fun commit(): String {
            if (failCommit) {
                throw java.io.IOException("disk full")
            }

            committed = true
            return "Downloads/$name"
        }

        override fun discard() {
            committed = false
        }
    }

    private class FakeUi : FileTransferUi {
        @Volatile
        var answer = true

        @Volatile
        var waitForever = false

        val asked = CopyOnWriteArrayList<Pair<String, Long>>()
        val files = CopyOnWriteArrayList<StoredFile>()
        val received = CopyOnWriteArrayList<String>()
        val failed = CopyOnWriteArrayList<Pair<String, String>>()

        override suspend fun confirmIncoming(supporter: String?, fileName: String, size: Long): Boolean {
            asked += fileName to size
            if (waitForever) {
                awaitCancellation()
            }

            return answer
        }

        @Volatile
        var failCommit = false

        override fun createIncoming(fileName: String, size: Long): IncomingFile = StoredFile(fileName).also {
            it.failCommit = failCommit
            files += it
        }

        override fun onFileReceived(fileName: String, location: String) {
            received += fileName
        }

        override fun onTransferFailed(fileName: String, reason: String) {
            failed += fileName to reason
        }
    }

    private class FakeContext : SessionContext {
        val sent = CopyOnWriteArrayList<Pair<String?, SessionPayload>>()

        @Volatile
        var recipients: List<String> = emptyList()

        /** Runs after each payload was recorded (lets a test react while a file is sent). */
        @Volatile
        var afterSend: suspend (String?, SessionPayload) -> Unit = { _, _ -> }

        override suspend fun send(viewerId: String?, payload: SessionPayload) {
            sent += viewerId to payload
            afterSend(viewerId, payload)
        }

        override fun recipientsOf(payload: SessionPayload): List<String> = recipients
    }
}
