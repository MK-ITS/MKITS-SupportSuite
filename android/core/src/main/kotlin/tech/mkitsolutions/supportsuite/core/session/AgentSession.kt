// SPDX-License-Identifier: AGPL-3.0-only
// Copyright (C) MK-ITSolutions and contributors

package tech.mkitsolutions.supportsuite.core.session

import com.google.protobuf.ByteString
import com.google.protobuf.InvalidProtocolBufferException
import kotlinx.coroutines.CoroutineScope
import kotlinx.coroutines.cancelChildren
import kotlinx.coroutines.coroutineScope
import kotlinx.coroutines.delay
import kotlinx.coroutines.Job
import kotlinx.coroutines.launch
import kotlinx.coroutines.sync.Mutex
import kotlinx.coroutines.sync.withLock
import kotlinx.coroutines.withTimeoutOrNull
import tech.mkitsolutions.supportsuite.core.crypto.E2EKeyPair
import tech.mkitsolutions.supportsuite.core.crypto.E2ERole
import tech.mkitsolutions.supportsuite.core.crypto.SessionCipher
import tech.mkitsolutions.supportsuite.core.crypto.SessionCrypto
import tech.mkitsolutions.supportsuite.core.crypto.SessionCryptoException
import tech.mkitsolutions.supportsuite.core.protocol.PayloadChannels
import tech.mkitsolutions.supportsuite.core.protocol.ProtocolVersion
import tech.mkitsolutions.supportsuite.core.protocol.ViewerPermission
import tech.mkitsolutions.supportsuite.core.transport.FrameConnection
import tech.mkitsolutions.supportsuite.core.transport.FrameConnector
import tech.mkitsolutions.supportsuite.protocol.v0.AdHocCode
import tech.mkitsolutions.supportsuite.protocol.v0.Authenticate
import tech.mkitsolutions.supportsuite.protocol.v0.ChatMessage
import tech.mkitsolutions.supportsuite.protocol.v0.ConsentRequest
import tech.mkitsolutions.supportsuite.protocol.v0.ConsentResponse
import tech.mkitsolutions.supportsuite.protocol.v0.EndSession
import tech.mkitsolutions.supportsuite.protocol.v0.Frame
import tech.mkitsolutions.supportsuite.protocol.v0.Hello
import tech.mkitsolutions.supportsuite.protocol.v0.KeyExchange
import tech.mkitsolutions.supportsuite.protocol.v0.MachineInfo
import tech.mkitsolutions.supportsuite.protocol.v0.PeerRole
import tech.mkitsolutions.supportsuite.protocol.v0.Pong
import tech.mkitsolutions.supportsuite.protocol.v0.Resume
import tech.mkitsolutions.supportsuite.protocol.v0.SessionData
import tech.mkitsolutions.supportsuite.protocol.v0.SessionPayload
import tech.mkitsolutions.supportsuite.protocol.v0.SessionStatus
import java.io.IOException
import java.net.URI
import java.security.GeneralSecurityException
import java.util.concurrent.ConcurrentHashMap

/** What an ad-hoc session needs to connect. */
data class AgentSessionOptions(
    /** The server's address as the customer entered it, e.g. `https://support.example.com`. */
    val server: URI,
    /** The session code the supporter gave the customer. */
    val code: String,
    val machine: MachineInfo,
    val productVersion: String,
    /** How long a lost connection is retried with the resume token (the server keeps the session about a minute). */
    val reconnectWindowMillis: Long = 55_000,
    /** First wait between reconnect attempts; doubled up to [MAX_RECONNECT_DELAY_MILLIS]. */
    val reconnectInitialDelayMillis: Long = 1_000,
    /**
     * A connection that delivers no frame for this long counts as lost (the server pings every 30 s): a dropped NAT
     * mapping or a network switch often leave a dead TCP connection without any error, for many minutes.
     */
    val idleTimeoutMillis: Long = 90_000,
)

/** Why [AgentSession.run] returned: the server's end reason, or an error code (`ErrorCodes` of the server). */
data class AgentSessionResult(val endReason: String?, val errorCode: String?) {
    val succeeded: Boolean get() = errorCode == null
}

/**
 * One ad-hoc support session from the Android agent's point of view – the same protocol as the C# agent core
 * (`AgentSession` + `SessionEngine`): handshake, authentication with the session code, consent per supporter, an
 * end-to-end key exchange per supporter, decrypted payloads for the feature handlers, every payload checked against
 * its channel and the supporter's permissions. The server never sees payloads in plaintext.
 *
 * A lost connection is restored with the one-time resume token within [AgentSessionOptions.reconnectWindowMillis]
 * (keys are bound to a connection: supporters run a new key exchange afterwards).
 *
 * Not yet: recording (sessions that must be recorded are refused by the server because this agent does not announce
 * `recording.v0`).
 */
class AgentSession(
    private val options: AgentSessionOptions,
    private val connector: FrameConnector,
    private val ui: AgentUserInterface,
    private val handlers: List<ChannelHandler>,
) : SessionContext {
    private val viewers = ConcurrentHashMap<String, Viewer>()

    /**
     * Viewers the customer allowed in this session's consent dialog. Ad-hoc sessions always ask (ADR-0014), so a key
     * exchange is only answered for these – the agent does not rely on the server alone for consent. Kept across
     * reconnects of the same session (the server re-announces allowed viewers without asking again).
     */
    private val consented = ConcurrentHashMap.newKeySet<String>()

    // Open consent questions per viewer: cancelled when that viewer leaves (or asks again), so no stale question stays
    // on the customer's screen – while it is open, supporters' input is paused.
    private val consentQuestions = ConcurrentHashMap<String, Job>()

    @Volatile
    private var connection: FrameConnection? = null

    @Volatile
    private var sessionId: String? = null

    @Volatile
    private var endedBySelf = false

    @Volatile
    private var resumeToken: String? = null

    /**
     * Connects, authenticates and runs until the session ends, the customer ends it or a lost connection cannot be
     * restored in time.
     */
    suspend fun run(): AgentSessionResult = coroutineScope {
        ui.onStatusChanged(AgentStatus.CONNECTING, options.server.host)
        val error = connectAndAuthenticate(resume = false)
        if (error != null) fail(error) else runConnected(this)
    }

    private suspend fun runConnected(scope: CoroutineScope): AgentSessionResult {
        while (true) {
            val socket = connection ?: return fail(ERROR_CONNECTION_LOST)
            val ended = try {
                receiveLoop(scope, socket)
            } catch (e: IOException) {
                null // sending failed: the connection is gone
            } finally {
                scope.coroutineContext.cancelChildren() // e.g. an open consent question; it is asked again after a resume
                socket.close()
                resetViewers() // keys belong to the connection; the server re-announces the supporters
                connection = null
            }

            if (ended != null) {
                return ended
            }

            if (endedBySelf) {
                return endedByCustomer()
            }

            ui.onStatusChanged(AgentStatus.RECONNECTING, null)
            val error = reconnect()
            if (endedBySelf) {
                if (error != null) {
                    return endedByCustomer()
                }

                end() // ended while reconnecting: tell the server now, then wait for its confirmation
            } else if (error != null) {
                return fail(error)
            }
        }
    }

    /** The customer ended the session ("End session" is always available). */
    suspend fun end() {
        endedBySelf = true
        val socket = connection ?: return
        val id = sessionId ?: return
        try {
            socket.send(Frame.newBuilder().setEndSession(EndSession.newBuilder().setSessionId(id).setReason(REASON_ENDED_BY_CUSTOMER)).build())
        } catch (e: IOException) {
            socket.close() // the connection is gone anyway
        }
    }

    override fun displayNameOf(viewerId: String): String? = viewers[viewerId]?.displayName

    override fun recipientsOf(payload: SessionPayload): List<String> {
        val required = ViewerPermission.requiredFor(PayloadChannels.channelOf(payload).number)
        return viewers.values.filter { it.cipher != null && it.permissions.containsAll(required) }.map { it.id }
    }

    override suspend fun send(viewerId: String?, payload: SessionPayload) {
        val socket = connection ?: return
        val id = sessionId ?: return
        val channel = PayloadChannels.channelOf(payload).number
        val required = ViewerPermission.requiredFor(channel)
        val targets = if (viewerId == null) viewers.values.toList() else listOfNotNull(viewers[viewerId])
        val plaintext = payload.toByteArray()
        if (plaintext.size > ProtocolVersion.MAX_PAYLOAD_BYTES) {
            return // the relay would close the connection (and end the session for every supporter): not sent
        }

        for (viewer in targets) {
            if (!viewer.permissions.containsAll(required)) {
                continue
            }

            // Encrypt and send under the viewer's lock: sequence numbers must reach the wire in order.
            viewer.sendLock.withLock {
                val cipher = viewer.cipher ?: return@withLock
                val (sequence, ciphertext) = try {
                    cipher.encrypt(channel, plaintext)
                } catch (e: SessionCryptoException) {
                    return@withLock // the keys were just replaced or dropped
                }

                socket.send(
                    Frame.newBuilder().setSessionData(
                        SessionData.newBuilder().setSessionId(id).setViewerId(viewer.id).setChannel(channel)
                            .setSequence(sequence).setCiphertext(ByteString.copyFrom(ciphertext)),
                    ).build(),
                )
            }
        }
    }

    // ------------------------------------------------------------------ connection

    /** Connects and authenticates (with the code, or with the resume token); `null` on success, else the error code. */
    private suspend fun connectAndAuthenticate(resume: Boolean): String? {
        val socket = try {
            connector.connect(agentEndpoint(options.server))
        } catch (e: IOException) {
            return ERROR_CONNECTION_FAILED
        }

        val error = try {
            handshake(socket, resume)
        } catch (e: IOException) {
            ERROR_CONNECTION_FAILED
        }

        if (error != null) {
            socket.close()
            return error
        }

        connection = socket
        return null
    }

    /**
     * Retries with the resume token until it works, the session is gone or the window is over. Waits before every
     * attempt (also the first), so a flapping network is not hammered.
     */
    private suspend fun reconnect(): String? {
        if (sessionId == null || resumeToken == null) {
            return ERROR_CONNECTION_LOST // lost before the session was assigned: a resume can never work
        }

        val deadline = System.nanoTime() + options.reconnectWindowMillis * 1_000_000
        var wait = options.reconnectInitialDelayMillis
        var lastError = ERROR_CONNECTION_LOST
        while (System.nanoTime() < deadline && !endedBySelf) {
            delay(RetryDelay.jitter(wait))
            wait = minOf(wait * 2, MAX_RECONNECT_DELAY_MILLIS)
            if (endedBySelf) {
                break
            }

            val error = connectAndAuthenticate(resume = true) ?: return null
            if (error == ERROR_AUTH_FAILED || error == ERROR_SESSION_ENDED) {
                return error // the session is gone – retrying cannot help
            }

            lastError = if (error == ERROR_CONNECTION_FAILED) ERROR_CONNECTION_LOST else error
        }

        return lastError
    }

    /** Returns `null` on success, otherwise the error code. */
    private suspend fun handshake(socket: FrameConnection, resume: Boolean): String? {
        socket.send(
            Frame.newBuilder().setHello(
                Hello.newBuilder()
                    .setProtocolMajor(ProtocolVersion.MAJOR)
                    .setProtocolMinor(ProtocolVersion.MINOR)
                    .setRole(PeerRole.PEER_ROLE_AGENT)
                    .setPlatform(PLATFORM)
                    .setProductVersion(options.productVersion),
            ).build(),
        )

        val ack = socket.receive()
        if (ack?.bodyCase != Frame.BodyCase.HELLO_ACK) {
            return errorOf(ack) ?: ERROR_PROTOCOL_MISMATCH
        }

        val authenticate = Authenticate.newBuilder()
        if (resume) {
            authenticate.setResume(Resume.newBuilder().setSessionId(sessionId.orEmpty()).setToken(resumeToken.orEmpty()))
        } else {
            authenticate.setAdHocCode(AdHocCode.newBuilder().setCode(options.code).setMachine(options.machine))
        }

        socket.send(Frame.newBuilder().setAuthenticate(authenticate).build())

        val result = socket.receive()
        if (result?.bodyCase != Frame.BodyCase.AUTH_RESULT || !result.authResult.ok) {
            return errorOf(result) ?: ERROR_AUTH_FAILED
        }

        resumeToken = result.authResult.resumeToken.ifEmpty { null } // one-time: replaced on every (re)connect
        return null
    }

    // ------------------------------------------------------------------ receive

    /** The session's result when it ended, `null` when the connection was lost. */
    private suspend fun receiveLoop(scope: CoroutineScope, socket: FrameConnection): AgentSessionResult? {
        while (true) {
            // Nothing at all for idleTimeoutMillis (not even the server's ping): lost, reconnect.
            val frame = withTimeoutOrNull(options.idleTimeoutMillis) { socket.receive() } ?: return null
            when (frame.bodyCase) {
                Frame.BodyCase.SESSION_ASSIGNED -> {
                    if (sessionId != frame.sessionAssigned.sessionId) {
                        resetViewers()
                        consented.clear()
                    }

                    sessionId = frame.sessionAssigned.sessionId
                    ui.onStatusChanged(AgentStatus.WAITING_FOR_SUPPORTER, frame.sessionAssigned.operatorName)
                }
                Frame.BodyCase.SESSION_STATE -> onSessionState(frame.sessionState.status, frame.sessionState.endReason)?.let { return it }
                Frame.BodyCase.VIEWER_JOINED -> {
                    val joined = frame.viewerJoined
                    viewers.put(joined.viewerId, Viewer(joined.viewerId, joined.displayName, ViewerPermission.parse(joined.permissionsList)))?.let { gone(it) }
                    publishSupporters()
                }
                Frame.BodyCase.VIEWER_LEFT -> {
                    consented.remove(frame.viewerLeft.viewerId)
                    consentQuestions.remove(frame.viewerLeft.viewerId)?.cancel()
                    viewers.remove(frame.viewerLeft.viewerId)?.let { gone(it) }
                    publishSupporters()
                }
                // Never block the receive loop while the question is open.
                Frame.BodyCase.CONSENT_REQUEST -> {
                    val viewerId = frame.consentRequest.viewerId
                    consentQuestions.remove(viewerId)?.cancel() // asked again (e.g. after a resume): one question per viewer
                    val question = scope.launch { askConsent(socket, frame.consentRequest) }
                    consentQuestions[viewerId] = question
                    question.invokeOnCompletion { consentQuestions.remove(viewerId, question) }
                }
                Frame.BodyCase.KEY_EXCHANGE -> onKeyExchange(socket, frame.keyExchange)
                Frame.BodyCase.SESSION_DATA -> onSessionData(frame.sessionData)
                Frame.BodyCase.PING -> socket.send(Frame.newBuilder().setPong(Pong.newBuilder().setTimestampMs(frame.ping.timestampMs)).build())
                Frame.BodyCase.ERROR -> return AgentSessionResult(null, frame.error.code).also { ui.onStatusChanged(AgentStatus.ENDED, frame.error.code) }
                else -> Unit // unknown or irrelevant frames are ignored (forward compatibility)
            }
        }
    }

    private fun onSessionState(status: SessionStatus, endReason: String): AgentSessionResult? {
        when (status) {
            SessionStatus.SESSION_STATUS_WAITING_FOR_VIEWER -> ui.onStatusChanged(AgentStatus.WAITING_FOR_SUPPORTER, null)
            SessionStatus.SESSION_STATUS_AWAITING_CONSENT -> ui.onStatusChanged(AgentStatus.AWAITING_CONSENT, null)
            SessionStatus.SESSION_STATUS_ACTIVE -> ui.onStatusChanged(AgentStatus.ACTIVE, null)
            SessionStatus.SESSION_STATUS_ENDED -> {
                val reason = endReason.ifEmpty { "ended" }
                ui.onStatusChanged(AgentStatus.ENDED, reason)
                return AgentSessionResult(reason, null)
            }
            else -> Unit
        }

        return null
    }

    private suspend fun askConsent(socket: FrameConnection, request: ConsentRequest) {
        val granted = ui.requestConsent(ConsentPrompt(options.server.host.orEmpty(), request.supporterDisplayName, request.requestedPermissionsList))
        if (granted) {
            consented.add(request.viewerId) // before the answer: the viewer's key exchange follows it
        } else {
            consented.remove(request.viewerId) // the latest answer counts, also after an earlier "allow"
        }

        try {
            socket.send(
                Frame.newBuilder().setConsentResponse(
                    ConsentResponse.newBuilder().setSessionId(request.sessionId).setViewerId(request.viewerId).setGranted(granted),
                ).build(),
            )
        } catch (e: IOException) {
            // connection lost; the session ends
        }
    }

    /** The viewer starts the key exchange; the agent answers with its own ephemeral key. */
    private suspend fun onKeyExchange(socket: FrameConnection, exchange: KeyExchange) {
        val id = sessionId ?: return
        val viewer = viewers[exchange.viewerId] ?: return
        if (exchange.viewerId !in consented) {
            return // never allowed by the customer: no keys, so no screen and no input (defense against a rogue server)
        }

        val own = E2EKeyPair()
        val viewerKey = exchange.ephemeralPublicKey.toByteArray()
        val cipher = try {
            SessionCrypto.establish(E2ERole.AGENT, own, id, own.publicKey, viewerKey)
        } catch (e: GeneralSecurityException) {
            return // invalid key from the viewer – no session plane for it
        }

        viewer.replaceCipher(cipher)
        socket.send(
            Frame.newBuilder().setKeyExchange(
                KeyExchange.newBuilder().setSessionId(id).setViewerId(viewer.id).setEphemeralPublicKey(ByteString.copyFrom(own.publicKey)),
            ).build(),
        )

        ui.onSecurityCode(viewer.displayName, SessionCrypto.computeSecurityCode(id, own.publicKey, viewerKey))
        for (handler in handlers) {
            handler.onViewerReady(this, viewer.id)
        }
    }

    private suspend fun onSessionData(data: SessionData) {
        val viewer = viewers[data.viewerId] ?: return
        val cipher = viewer.cipher ?: return
        if (!viewer.permissions.containsAll(ViewerPermission.requiredFor(data.channel))) {
            return // the relay enforces permissions too – defense in depth
        }

        val plaintext = cipher.decrypt(data.channel, data.sequence, data.ciphertext.toByteArray()) ?: return
        val payload = try {
            SessionPayload.parseFrom(plaintext)
        } catch (e: InvalidProtocolBufferException) {
            return
        }

        if (!PayloadChannels.matches(data.channel, payload)) {
            return
        }

        if (payload.bodyCase == SessionPayload.BodyCase.CHAT_MESSAGE && payload.chatMessage.text.isNotBlank()) {
            passChatOn(viewer, payload.chatMessage.text)
        }

        for (handler in handlers) {
            handler.handle(this, viewer.id, payload)
        }
    }

    /** Shows a supporter's message to the other supporters too: they saw only the customer's answers. The relay has no key for it. */
    private suspend fun passChatOn(author: Viewer, text: String) {
        val message = ChatMessage.newBuilder().setAuthor(author.displayName.take(ChatHandler.MAX_AUTHOR)).setText(text.take(ChatHandler.MAX_TEXT))
            .setTimestampMs(System.currentTimeMillis()).setFromSupporter(true)
        val payload = SessionPayload.newBuilder().setChatMessage(message).build()
        for (other in viewers.values.filter { it !== author }) {
            send(other.id, payload)
        }
    }

    // ------------------------------------------------------------------ helpers

    private fun endedByCustomer(): AgentSessionResult {
        ui.onStatusChanged(AgentStatus.ENDED, REASON_ENDED_BY_CUSTOMER)
        return AgentSessionResult(REASON_ENDED_BY_CUSTOMER, null)
    }

    private fun fail(code: String): AgentSessionResult {
        ui.onStatusChanged(AgentStatus.ENDED, code)
        return AgentSessionResult(null, code)
    }

    private fun gone(viewer: Viewer) {
        viewer.replaceCipher(null)
        for (handler in handlers) {
            handler.onViewerGone(viewer.id)
        }
    }

    private fun resetViewers() {
        for (question in consentQuestions.values) {
            question.cancel()
        }
        consentQuestions.clear()

        for (viewer in viewers.values) {
            gone(viewer)
        }

        viewers.clear()
        publishSupporters()
    }

    private fun publishSupporters() = ui.onSupportersChanged(viewers.values.map { it.displayName })

    /** One connected supporter, its permissions and its end-to-end cipher. */
    private class Viewer(val id: String, val displayName: String, val permissions: Set<ViewerPermission>) {
        val sendLock = Mutex()

        @Volatile
        var cipher: SessionCipher? = null
            private set

        fun replaceCipher(next: SessionCipher?) {
            val previous = cipher
            cipher = next
            previous?.close()
        }
    }

    companion object {
        const val PLATFORM = "android"
        const val REASON_ENDED_BY_CUSTOMER = "ended_by_customer"

        /** Error codes of the server (`ErrorCodes.cs`) and of this agent. */
        const val ERROR_AUTH_FAILED = "AUTH_FAILED"
        const val ERROR_SESSION_ENDED = "SESSION_ENDED"
        const val ERROR_PROTOCOL_MISMATCH = "PROTOCOL_MISMATCH"
        const val ERROR_CONNECTION_FAILED = "CONNECTION_FAILED"
        const val ERROR_CONNECTION_LOST = "CONNECTION_LOST"

        /** Longest wait between reconnect attempts. */
        const val MAX_RECONNECT_DELAY_MILLIS = 10_000L

        /**
         * `wss://host[:port]/ws/agent` for the server the customer entered (`ws://` only for `http://` development
         * servers, like the other agents). Only scheme, host and port are used.
         */
        fun agentEndpoint(server: URI): String {
            val scheme = when (server.scheme?.lowercase()) {
                "https" -> "wss"
                "http" -> "ws"
                else -> throw IllegalArgumentException("The server address must start with https:// (http:// only for development servers).")
            }

            val host = server.host ?: throw IllegalArgumentException("The server address has no host.")
            val port = if (server.port == -1) "" else ":${server.port}"
            val hostPart = if (host.contains(':') && !host.startsWith("[")) "[$host]" else host
            return "$scheme://$hostPart$port/ws/agent"
        }

        private fun errorOf(frame: Frame?): String? =
            if (frame?.bodyCase == Frame.BodyCase.ERROR) frame.error.code else null
    }
}
