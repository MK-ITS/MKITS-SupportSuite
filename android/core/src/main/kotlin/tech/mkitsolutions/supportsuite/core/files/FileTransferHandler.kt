// SPDX-License-Identifier: AGPL-3.0-only
// Copyright (C) MK-ITSolutions and contributors

package tech.mkitsolutions.supportsuite.core.files

import com.google.protobuf.ByteString
import kotlinx.coroutines.CompletableDeferred
import kotlinx.coroutines.CoroutineScope
import kotlinx.coroutines.async
import kotlinx.coroutines.awaitAll
import kotlinx.coroutines.coroutineScope
import kotlinx.coroutines.flow.MutableStateFlow
import kotlinx.coroutines.flow.first
import kotlinx.coroutines.flow.update
import kotlinx.coroutines.launch
import kotlinx.coroutines.selects.select
import kotlinx.coroutines.withTimeoutOrNull
import tech.mkitsolutions.supportsuite.core.session.ChannelHandler
import tech.mkitsolutions.supportsuite.core.session.SessionContext
import tech.mkitsolutions.supportsuite.protocol.v0.FileAck
import tech.mkitsolutions.supportsuite.protocol.v0.FileCancel
import tech.mkitsolutions.supportsuite.protocol.v0.FileChunk
import tech.mkitsolutions.supportsuite.protocol.v0.FileComplete
import tech.mkitsolutions.supportsuite.protocol.v0.FileDecision
import tech.mkitsolutions.supportsuite.protocol.v0.FileOffer
import tech.mkitsolutions.supportsuite.protocol.v0.SessionPayload
import java.io.IOException
import java.io.InputStream
import java.security.MessageDigest
import java.util.UUID
import java.util.concurrent.ConcurrentHashMap
import java.util.concurrent.atomic.AtomicBoolean
import java.util.concurrent.atomic.AtomicLong
import java.util.concurrent.atomic.AtomicReference

/** A file being received; it only becomes visible under its name after [commit]. */
interface IncomingFile {
    fun write(data: ByteArray)

    /**
     * Makes the complete, verified file visible; returns where it is (for the customer). Throws [IOException] if the file
     * did not become visible – the sender is told it was saved only after this returned.
     */
    fun commit(): String

    /** Removes what was written so far. */
    fun discard()
}

/** The customer's side of file transfers (on Android: a dialog and the Downloads folder). */
interface FileTransferUi {
    /** Asks whether to accept an incoming file of [supporter] (the server's name; `null`: unknown); [fileName] is already sanitized. */
    suspend fun confirmIncoming(supporter: String?, fileName: String, size: Long): Boolean

    /** Starts storing an accepted file. Throws [IOException] if it cannot be stored. */
    fun createIncoming(fileName: String, size: Long): IncomingFile

    fun onFileReceived(fileName: String, location: String)

    /** A transfer failed or was cancelled (`cancelled`, `checksum`, `invalid_chunk`, `io`, `connection`). */
    fun onTransferFailed(fileName: String, reason: String)
}

/** A file the customer chose to send; [open] is called once per supporter who accepts. */
class OutgoingFile(val name: String, val size: Long, val open: () -> InputStream)

/**
 * File transfer in both directions (docs/protocol.md §5, threat T14), like `FileTransferHandler` in the C# agent core:
 * incoming files only after the customer agreed (unanswered within [questionTimeoutMillis] – a little shorter than the
 * sender's [decisionTimeoutMillis], so a last-moment answer still arrives – counts as no; a withdrawn offer or a departing
 * supporter closes the question), names
 * sanitized, chunks in order and within the announced size, SHA-256 verified before the file becomes visible, at most
 * [MAX_CONCURRENT_INCOMING] at a time. Files are never opened automatically. A file being sent stops when the supporter
 * cancels it (also after accepting) or leaves.
 */
class FileTransferHandler(
    private val ui: FileTransferUi,
    private val scope: CoroutineScope,
    private val decisionTimeoutMillis: Long = DECISION_TIMEOUT_MILLIS,
    private val ackTimeoutMillis: Long = TransferFiles.ACK_TIMEOUT_MILLIS,
    private val saveTimeoutMillis: Long = TransferFiles.SAVE_TIMEOUT_MILLIS,
    private val questionTimeoutMillis: Long = questionTimeoutFor(decisionTimeoutMillis),
) : ChannelHandler {
    private val incoming = ConcurrentHashMap<String, Incoming>()

    /** Open questions to the customer; completed when the supporter withdraws the offer or leaves. */
    private val asking = ConcurrentHashMap<String, CompletableDeferred<Unit>>()

    /**
     * Guards the move of an offer from [asking] to [incoming] against withdrawals and duplicate offers: a FileCancel or a
     * departing supporter finds the offer in exactly one of the two.
     */
    private val gate = Any()
    private val pendingDecisions = ConcurrentHashMap<String, CompletableDeferred<Boolean>>()

    /** Files being sent to a supporter. */
    private val outgoing = ConcurrentHashMap<String, Outgoing>()

    @Volatile
    private var context: SessionContext? = null

    override suspend fun onViewerReady(context: SessionContext, viewerId: String) {
        this.context = context
    }

    override suspend fun handle(context: SessionContext, viewerId: String, payload: SessionPayload) {
        this.context = context
        when (payload.bodyCase) {
            // The question may stay open for a while: never block the receive loop with it.
            SessionPayload.BodyCase.FILE_OFFER -> scope.launch { offer(context, viewerId, payload.fileOffer) }
            SessionPayload.BodyCase.FILE_CHUNK -> chunk(context, viewerId, payload.fileChunk)
            SessionPayload.BodyCase.FILE_COMPLETE -> complete(context, viewerId, payload.fileComplete)
            SessionPayload.BodyCase.FILE_CANCEL -> {
                val key = key(viewerId, payload.fileCancel.transferId)
                val (question, transfer) = synchronized(gate) { asking.remove(key) to incoming.remove(key) }
                question?.complete(Unit) // a later "accept" must not create a file nobody sends
                transfer?.let {
                    it.file.discard()
                    ui.onTransferFailed(it.name, "cancelled")
                }
                pendingDecisions.remove(key)?.complete(false)
                // The supporter gave up on a file it accepted (storage, checksum …): stop sending it.
                outgoing[key]?.stop(payload.fileCancel.reason.ifEmpty { "cancelled" })
            }
            SessionPayload.BodyCase.FILE_ACK -> outgoing[key(viewerId, payload.fileAck.transferId)]?.let {
                it.acknowledge(payload.fileAck.received)
                if (payload.fileAck.saved) {
                    it.markSaved()
                }
            }
            // Only the viewer that was asked can answer for itself.
            SessionPayload.BodyCase.FILE_DECISION ->
                pendingDecisions.remove(key(viewerId, payload.fileDecision.transferId))?.complete(payload.fileDecision.accepted)
            else -> Unit
        }
    }

    override fun onViewerGone(viewerId: String) {
        val prefix = "$viewerId/"
        val (questions, transfers) = synchronized(gate) {
            asking.keys.filter { it.startsWith(prefix) }.mapNotNull { asking.remove(it) } to
                incoming.keys.filter { it.startsWith(prefix) }.mapNotNull { incoming.remove(it) }
        }
        questions.forEach { it.complete(Unit) }
        transfers.forEach { it.file.discard() }

        for (key in pendingDecisions.keys.filter { it.startsWith(prefix) }) {
            pendingDecisions.remove(key)?.complete(false)
        }

        for ((key, sending) in outgoing) {
            if (key.startsWith(prefix)) {
                sending.stop("connection")
            }
        }
    }

    /**
     * Offers [file] to every supporter allowed to receive files; each decides on its own and only those who accept get
     * the content. Returns `true` if at least one supporter received it completely; what went wrong is reported only if none did.
     */
    suspend fun sendFile(file: OutgoingFile): Boolean {
        val target = context ?: return false
        val transferId = UUID.randomUUID().toString().replace("-", "")
        val offer = SessionPayload.newBuilder()
            .setFileOffer(FileOffer.newBuilder().setTransferId(transferId).setName(TransferFiles.sanitizeFileName(file.name)).setSize(file.size))
            .build()
        val viewers = target.recipientsOf(offer)
        if (viewers.isEmpty() || file.size < 0 || file.size > TransferFiles.MAX_FILE_SIZE) {
            return false
        }

        val decisions = viewers.associateWith { CompletableDeferred<Boolean>().also { decision -> pendingDecisions[key(it, transferId)] = decision } }
        try {
            for (viewer in viewers) {
                target.send(viewer, offer)
            }

            // To each as soon as it accepted: a supporter who is away must not hold up the others.
            val failures = coroutineScope {
                decisions.map { (viewer, decision) ->
                    async { if (withTimeoutOrNull(decisionTimeoutMillis) { decision.await() } == true) stream(target, viewer, transferId, file) else DECLINED }
                }.awaitAll()
            }
            if (failures.any { it == null }) {
                return true // the supporters who did not get it see that on their side
            }

            failures.filterNotNull().filter { it != DECLINED }.distinct().forEach { ui.onTransferFailed(TransferFiles.sanitizeFileName(file.name), it) }
            return false
        } finally {
            for (viewer in viewers) {
                pendingDecisions.remove(key(viewer, transferId))
            }
        }
    }

    /** Sends the content to one supporter; `null`, or why not: it cancelled or left, or the file could not be read. */
    private suspend fun stream(context: SessionContext, viewerId: String, transferId: String, file: OutgoingFile): String? {
        val key = key(viewerId, transferId)
        val sending = Outgoing()
        val stopped = sending.stopped
        outgoing[key] = sending
        try {
            val digest = MessageDigest.getInstance("SHA-256")
            val buffer = ByteArray(TransferFiles.CHUNK_SIZE)
            var offset = 0L
            file.open().use { input ->
                while (offset < file.size) {
                    stopped.get()?.let { return it }

                    // Flow control: at most ACK_WINDOW bytes ahead of what the supporter stored.
                    if (!sending.awaitWindow(offset, ackTimeoutMillis)) {
                        if (stopped.get() == TIMEOUT) {
                            cancel(context, viewerId, transferId, TIMEOUT) // still there, but stopped answering
                        }
                        return stopped.get() ?: TIMEOUT
                    }

                    val read = input.read(buffer, 0, minOf(buffer.size.toLong(), file.size - offset).toInt())
                    if (read < 0) {
                        break // shorter than announced: the receiver rejects it
                    }

                    digest.update(buffer, 0, read)
                    val chunk = FileChunk.newBuilder().setTransferId(transferId).setOffset(offset).setData(ByteString.copyFrom(buffer, 0, read))
                    context.send(viewerId, SessionPayload.newBuilder().setFileChunk(chunk).build())
                    offset += read
                }
            }

            stopped.get()?.let { return it }

            val complete = FileComplete.newBuilder().setTransferId(transferId).setSha256(ByteString.copyFrom(digest.digest()))
            context.send(viewerId, SessionPayload.newBuilder().setFileComplete(complete).build())

            // Sent is not saved: the supporter's side may still fail the checksum or have nowhere to put the file.
            if (!sending.awaitSaved(saveTimeoutMillis)) {
                return stopped.get() ?: "cancelled"
            }

            return null
        } catch (e: IOException) {
            // The file vanished or became unreadable: tell the supporter, so it does not wait for the rest.
            cancel(context, viewerId, transferId, "io")
            return "io"
        } finally {
            outgoing.remove(key)
        }
    }

    private suspend fun offer(context: SessionContext, viewerId: String, offer: FileOffer) {
        val key = key(viewerId, offer.transferId)
        val name = TransferFiles.sanitizeFileName(offer.name)
        val size = offer.size
        val withdrawn = CompletableDeferred<Unit>()
        var busy = false
        val acceptable = synchronized(gate) {
            // Open questions count toward the limit too: a supporter cannot queue up dialogs on the customer's screen.
            TransferFiles.isValidTransferId(offer.transferId) && size >= 0 && size <= TransferFiles.MAX_FILE_SIZE &&
                !incoming.containsKey(key) && !asking.containsKey(key) &&
                (incoming.size + asking.size < MAX_CONCURRENT_INCOMING).also { free -> busy = !free } && asking.putIfAbsent(key, withdrawn) == null
        }
        if (busy) {
            // Often the files of other supporters: "declined" would blame the customer, who was never asked.
            cancel(context, viewerId, offer.transferId, BUSY)
            return
        }

        if (!acceptable) {
            decide(context, viewerId, offer.transferId, false)
            return
        }

        try {
            // null: no answer in time or withdrawn; leaving the block closes the dialog.
            val answer = withTimeoutOrNull(questionTimeoutMillis) {
                coroutineScope {
                    val confirm = async { ui.confirmIncoming(context.displayNameOf(viewerId)?.take(MAX_SUPPORTER), name, size) }
                    select<Boolean?> {
                        confirm.onAwait { it }
                        withdrawn.onAwait { null }
                    }.also { confirm.cancel() }
                }
            }

            var failed = false
            val stillAsked = synchronized(gate) {
                // Still ours only if no FileCancel or departing supporter took it; the file is created in the same step,
                // so a later cancel finds it in [incoming].
                asking.remove(key, withdrawn).also { ours ->
                    if (ours && answer == true) {
                        try {
                            incoming[key] = Incoming(name, size, ui.createIncoming(name, size))
                        } catch (e: IOException) {
                            failed = true
                        }
                    }
                }
            }

            when {
                !stillAsked -> ui.onTransferFailed(name, "cancelled") // nobody waits for the answer: no decision
                failed -> {
                    ui.onTransferFailed(name, "io")
                    decide(context, viewerId, offer.transferId, false)
                }
                else -> {
                    if (answer == null) {
                        ui.onTransferFailed(name, TIMEOUT)
                    }
                    decide(context, viewerId, offer.transferId, answer == true)
                }
            }
        } finally {
            synchronized(gate) { asking.remove(key, withdrawn) }
        }
    }

    private suspend fun chunk(context: SessionContext, viewerId: String, chunk: FileChunk) {
        val transfer = incoming[key(viewerId, chunk.transferId)] ?: return
        val data = chunk.data
        // null: written; otherwise why the transfer fails (a protocol violation or a storage error).
        var stored = 0L
        val failure = synchronized(transfer) {
            if (chunk.offset != transfer.received || data.size() > TransferFiles.CHUNK_SIZE || transfer.received + data.size() > transfer.size) {
                "invalid_chunk"
            } else {
                try {
                    val bytes = data.toByteArray()
                    transfer.file.write(bytes)
                    transfer.digest.update(bytes)
                    transfer.received += bytes.size
                    stored = transfer.received
                    null
                } catch (e: IOException) {
                    "io"
                }
            }
        }

        if (failure != null) {
            fail(context, viewerId, chunk.transferId, transfer, failure)
        } else {
            // Stored: the supporter may send more (flow control).
            context.send(viewerId, SessionPayload.newBuilder().setFileAck(FileAck.newBuilder().setTransferId(chunk.transferId).setReceived(stored)).build())
        }
    }

    private suspend fun complete(context: SessionContext, viewerId: String, complete: FileComplete) {
        val transfer = incoming.remove(key(viewerId, complete.transferId)) ?: return
        val digest = synchronized(transfer) { transfer.digest.digest() }
        if (transfer.received != transfer.size || !MessageDigest.isEqual(digest, complete.sha256.toByteArray())) {
            transfer.file.discard()
            ui.onTransferFailed(transfer.name, "checksum")
            cancel(context, viewerId, complete.transferId, "checksum")
            return
        }

        val location = try {
            transfer.file.commit()
        } catch (e: IOException) {
            // Without a word the supporter would see the file as sent.
            transfer.file.discard()
            ui.onTransferFailed(transfer.name, "io")
            cancel(context, viewerId, complete.transferId, "io")
            return
        }

        ui.onFileReceived(transfer.name, location)
        val saved = FileAck.newBuilder().setTransferId(complete.transferId).setReceived(transfer.size).setSaved(true)
        context.send(viewerId, SessionPayload.newBuilder().setFileAck(saved).build())
    }

    private suspend fun fail(context: SessionContext, viewerId: String, transferId: String, transfer: Incoming, reason: String) {
        incoming.remove(key(viewerId, transferId))
        transfer.file.discard()
        ui.onTransferFailed(transfer.name, reason)
        cancel(context, viewerId, transferId, reason)
    }

    private suspend fun cancel(context: SessionContext, viewerId: String, transferId: String, reason: String) =
        context.send(viewerId, SessionPayload.newBuilder().setFileCancel(FileCancel.newBuilder().setTransferId(transferId).setReason(reason)).build())

    private suspend fun decide(context: SessionContext, viewerId: String, transferId: String, accepted: Boolean) =
        context.send(viewerId, SessionPayload.newBuilder().setFileDecision(FileDecision.newBuilder().setTransferId(transferId).setAccepted(accepted)).build())

    /**
     * A file being sent: why the supporter stopped it (`null` while it goes on), what it has stored so far, and whether
     * it confirmed the stored file.
     */
    private class Outgoing {
        val stopped = AtomicReference<String?>(null)
        private val acknowledged = AtomicLong(0)
        private val saved = AtomicBoolean(false)
        private val changes = MutableStateFlow(0L) // bumped on every acknowledgment, confirmation or stop

        fun markSaved() {
            if (saved.compareAndSet(false, true)) {
                changes.update { it + 1 }
            }
        }

        /** `false` if the supporter cancelled (checksum, storage) or left; no answer within [timeoutMillis] counts as saved. */
        suspend fun awaitSaved(timeoutMillis: Long): Boolean {
            withTimeoutOrNull(timeoutMillis) { changes.first { stopped.get() != null || saved.get() } }
            return stopped.get() == null
        }

        fun stop(reason: String) {
            if (stopped.compareAndSet(null, reason)) {
                changes.update { it + 1 }
            }
        }

        fun acknowledge(received: Long) {
            if (acknowledged.accumulateAndGet(received) { a, b -> maxOf(a, b) } == received) {
                changes.update { it + 1 }
            }
        }

        /** `true` once a chunk at [offset] is within the window; `false` if stopped or acknowledgments stopped (reason `timeout`). */
        suspend fun awaitWindow(offset: Long, timeoutMillis: Long): Boolean {
            val ready = withTimeoutOrNull(timeoutMillis) {
                changes.first { stopped.get() != null || offset - acknowledged.get() < TransferFiles.ACK_WINDOW }
            }
            if (ready == null) {
                stop(TIMEOUT)
            }
            return stopped.get() == null
        }
    }

    private class Incoming(val name: String, val size: Long, val file: IncomingFile) {
        val digest: MessageDigest = MessageDigest.getInstance("SHA-256")
        var received = 0L
    }

    companion object {
        const val MAX_CONCURRENT_INCOMING = 3
        const val DECISION_TIMEOUT_MILLIS = 120_000L

        /** The receiver's question: 10 s shorter than the sender waits (110 s), as `TransferFiles.QuestionTimeout` in C#. */
        const val QUESTION_TIMEOUT_MILLIS = 110_000L
        private const val TIMEOUT = "timeout"

        /** The supporter said no or did not answer: nothing more to explain. */
        private const val DECLINED = ""

        /** `FileCancel.reason` for an offer nobody is asked about: too many files at once (of all supporters). */
        private const val BUSY = "busy"
        private const val MAX_SUPPORTER = 100

        /** 10 s less than [decisionTimeoutMillis] – proportionally less for the short timeouts of the tests. */
        fun questionTimeoutFor(decisionTimeoutMillis: Long): Long = decisionTimeoutMillis - minOf(10_000L, decisionTimeoutMillis / 12)

        private fun key(viewerId: String, transferId: String) = "$viewerId/$transferId"
    }
}
