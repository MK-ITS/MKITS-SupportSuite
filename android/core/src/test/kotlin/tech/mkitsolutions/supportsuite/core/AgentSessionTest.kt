// SPDX-License-Identifier: AGPL-3.0-only
// Copyright (C) MK-ITSolutions and contributors

package tech.mkitsolutions.supportsuite.core

import com.google.protobuf.ByteString
import kotlinx.coroutines.CompletableDeferred
import kotlinx.coroutines.async
import kotlinx.coroutines.channels.Channel
import kotlinx.coroutines.runBlocking
import kotlinx.coroutines.withTimeout
import tech.mkitsolutions.supportsuite.core.crypto.E2EKeyPair
import tech.mkitsolutions.supportsuite.core.crypto.E2ERole
import tech.mkitsolutions.supportsuite.core.crypto.SessionCipher
import tech.mkitsolutions.supportsuite.core.crypto.SessionCrypto
import tech.mkitsolutions.supportsuite.core.session.AgentSession
import tech.mkitsolutions.supportsuite.core.session.AgentSessionOptions
import tech.mkitsolutions.supportsuite.core.session.AgentStatus
import tech.mkitsolutions.supportsuite.core.session.AgentUserInterface
import tech.mkitsolutions.supportsuite.core.session.ChatHandler
import tech.mkitsolutions.supportsuite.core.session.ConsentPrompt
import tech.mkitsolutions.supportsuite.core.transport.FrameConnection
import tech.mkitsolutions.supportsuite.core.transport.FrameConnector
import tech.mkitsolutions.supportsuite.protocol.v0.AuthResult
import tech.mkitsolutions.supportsuite.protocol.v0.ChatMessage
import tech.mkitsolutions.supportsuite.protocol.v0.ConsentRequest
import tech.mkitsolutions.supportsuite.protocol.v0.Error
import tech.mkitsolutions.supportsuite.protocol.v0.Frame
import tech.mkitsolutions.supportsuite.protocol.v0.HelloAck
import tech.mkitsolutions.supportsuite.protocol.v0.KeyEvent
import tech.mkitsolutions.supportsuite.protocol.v0.KeyExchange
import tech.mkitsolutions.supportsuite.protocol.v0.MachineInfo
import tech.mkitsolutions.supportsuite.protocol.v0.PeerRole
import tech.mkitsolutions.supportsuite.protocol.v0.SessionAssigned
import tech.mkitsolutions.supportsuite.protocol.v0.SessionData
import tech.mkitsolutions.supportsuite.protocol.v0.SessionPayload
import tech.mkitsolutions.supportsuite.protocol.v0.SessionState
import tech.mkitsolutions.supportsuite.protocol.v0.SessionStatus
import tech.mkitsolutions.supportsuite.protocol.v0.ViewerJoined
import java.io.IOException
import java.net.URI
import java.util.concurrent.CopyOnWriteArrayList
import kotlin.test.Test
import kotlin.test.assertEquals
import kotlin.test.assertFalse
import kotlin.test.assertNull
import kotlin.test.assertTrue

/** The agent session against a scripted server: the protocol steps the relay and a viewer would take. */
class AgentSessionTest {
    private val sessionId = "0192f0c4-1c2d-7a3b-8000-0000000000a1"
    private val options = AgentSessionOptions(
        URI("https://support.example.com"), "123456",
        MachineInfo.newBuilder().setMachineName("PHONE").setOsName("Android").setOsVersion("15").build(), "0.1.0-test",
    )

    @Test
    fun fullSession_consentKeyExchangeChatPermissionsAndEnd() = runBlocking {
        withTimeout(10_000) {
            val server = FakeConnection()
            val ui = RecordingUi(grant = true)
            val received = CompletableDeferred<String>()
            val chat = ChatHandler { _, text -> received.complete(text) }
            val session = AgentSession(options, connector { endpoint -> server.also { it.endpoint = endpoint } }, ui, listOf(chat))
            val run = async { session.run() }

            val hello = server.next().hello
            assertEquals("wss://support.example.com/ws/agent", server.endpoint)
            assertEquals(PeerRole.PEER_ROLE_AGENT, hello.role)
            assertEquals("android", hello.platform)
            server.push(Frame.newBuilder().setHelloAck(HelloAck.getDefaultInstance()).build())
            assertEquals("123456", server.next().authenticate.adHocCode.code)
            server.push(Frame.newBuilder().setAuthResult(AuthResult.newBuilder().setOk(true)).build())
            server.push(Frame.newBuilder().setSessionAssigned(SessionAssigned.newBuilder().setSessionId(sessionId).setOperatorName("Sam")).build())
            server.push(
                Frame.newBuilder().setViewerJoined(
                    ViewerJoined.newBuilder().setSessionId(sessionId).setViewerId("v1").setDisplayName("Sam").addPermissions("view"),
                ).build(),
            )
            server.push(
                Frame.newBuilder().setConsentRequest(
                    ConsentRequest.newBuilder().setSessionId(sessionId).setViewerId("v1").setSupporterDisplayName("Sam").addRequestedPermissions("view"),
                ).build(),
            )
            val consent = server.next().consentResponse
            assertTrue(consent.granted)
            assertEquals("v1", consent.viewerId)
            assertEquals("support.example.com", ui.prompts.single().serverHost)

            // The viewer's key exchange; the agent answers with its own key.
            val viewerKey = E2EKeyPair()
            server.push(
                Frame.newBuilder().setKeyExchange(
                    KeyExchange.newBuilder().setSessionId(sessionId).setViewerId("v1").setEphemeralPublicKey(ByteString.copyFrom(viewerKey.publicKey)),
                ).build(),
            )
            val answer = server.next().keyExchange
            assertEquals("v1", answer.viewerId)
            val agentKey = answer.ephemeralPublicKey.toByteArray()
            val viewer = SessionCrypto.establish(E2ERole.VIEWER, viewerKey, sessionId, agentKey, viewerKey.publicKey)
            assertEquals(SessionCrypto.computeSecurityCode(sessionId, agentKey, viewerKey.publicKey), ui.securityCode.await())

            // Chat from the viewer arrives; input is dropped (the viewer may only view).
            server.push(data(viewer, SessionPayload.newBuilder().setKeyEvent(KeyEvent.newBuilder().setCode("KeyA").setDown(true)).build()))
            server.push(data(viewer, SessionPayload.newBuilder().setChatMessage(ChatMessage.newBuilder().setText("hello phone")).build()))
            assertEquals("hello phone", received.await())

            // Chat from the customer reaches the viewer encrypted.
            assertTrue(chat.send("Customer", "hello Sam", 1))
            val sent = server.next().sessionData
            assertEquals("v1", sent.viewerId)
            val plaintext = viewer.decrypt(sent.channel, sent.sequence, sent.ciphertext.toByteArray())
            assertEquals("hello Sam", SessionPayload.parseFrom(plaintext).chatMessage.text)

            server.push(Frame.newBuilder().setSessionState(SessionState.newBuilder().setSessionId(sessionId).setStatus(SessionStatus.SESSION_STATUS_ENDED).setEndReason("ended_by_supporter")).build())
            val result = run.await()
            assertEquals("ended_by_supporter", result.endReason)
            assertTrue(result.succeeded)
            assertEquals(AgentStatus.ENDED, ui.statuses.last())
            assertTrue(server.closed)
        }
    }

    @Test
    fun wrongCode_isReportedAsTheServersError() = runBlocking {
        withTimeout(10_000) {
            val server = FakeConnection()
            val run = async { AgentSession(options, connector { server }, RecordingUi(grant = false), emptyList()).run() }

            server.next() // hello
            server.push(Frame.newBuilder().setHelloAck(HelloAck.getDefaultInstance()).build())
            server.next() // authenticate
            server.push(Frame.newBuilder().setError(Error.newBuilder().setCode("AUTH_FAILED")).build())

            val result = run.await()
            assertEquals("AUTH_FAILED", result.errorCode)
            assertFalse(result.succeeded)
        }
    }

    @Test
    fun declinedConsent_isSent_andConnectionLossIsAnError() = runBlocking {
        withTimeout(10_000) {
            val server = FakeConnection()
            val ui = RecordingUi(grant = false)
            val run = async { AgentSession(options, connector { server }, ui, emptyList()).run() }
            server.next()
            server.push(Frame.newBuilder().setHelloAck(HelloAck.getDefaultInstance()).build())
            server.next()
            server.push(Frame.newBuilder().setAuthResult(AuthResult.newBuilder().setOk(true)).build())
            server.push(Frame.newBuilder().setSessionAssigned(SessionAssigned.newBuilder().setSessionId(sessionId)).build())
            server.push(Frame.newBuilder().setConsentRequest(ConsentRequest.newBuilder().setSessionId(sessionId).setViewerId("v1").setSupporterDisplayName("Sam")).build())

            assertFalse(server.next().consentResponse.granted)
            server.disconnect()
            assertEquals(AgentSession.ERROR_CONNECTION_LOST, run.await().errorCode)
        }
    }

    @Test
    fun unreachableServer_isConnectionFailed() = runBlocking {
        val result = AgentSession(options, connector { throw IOException("offline") }, RecordingUi(grant = false), emptyList()).run()

        assertEquals(AgentSession.ERROR_CONNECTION_FAILED, result.errorCode)
        assertNull(result.endReason)
    }

    @Test
    fun keyExchangeFromAnUnknownViewer_isIgnored() = runBlocking {
        withTimeout(10_000) {
            val server = FakeConnection()
            val run = async { AgentSession(options, connector { server }, RecordingUi(grant = true), emptyList()).run() }
            server.next()
            server.push(Frame.newBuilder().setHelloAck(HelloAck.getDefaultInstance()).build())
            server.next()
            server.push(Frame.newBuilder().setAuthResult(AuthResult.newBuilder().setOk(true)).build())
            server.push(Frame.newBuilder().setSessionAssigned(SessionAssigned.newBuilder().setSessionId(sessionId)).build())
            server.push(Frame.newBuilder().setKeyExchange(KeyExchange.newBuilder().setViewerId("nobody").setEphemeralPublicKey(ByteString.copyFrom(E2EKeyPair().publicKey))).build())
            server.push(Frame.newBuilder().setSessionState(SessionState.newBuilder().setStatus(SessionStatus.SESSION_STATUS_ENDED)).build())

            assertEquals("ended", run.await().endReason)
            assertTrue(server.sent.none { it.bodyCase == Frame.BodyCase.KEY_EXCHANGE })
        }
    }

    private fun connector(open: (String) -> FrameConnection): FrameConnector = object : FrameConnector {
        override suspend fun connect(endpoint: String): FrameConnection = open(endpoint)
    }

    private fun data(viewer: SessionCipher, payload: SessionPayload): Frame {
        val channel = tech.mkitsolutions.supportsuite.core.protocol.PayloadChannels.channelOf(payload).number
        val (sequence, ciphertext) = viewer.encrypt(channel, payload.toByteArray())
        return Frame.newBuilder().setSessionData(
            SessionData.newBuilder().setSessionId(sessionId).setViewerId("v1").setChannel(channel).setSequence(sequence).setCiphertext(ByteString.copyFrom(ciphertext)),
        ).build()
    }

    /** The server side of the connection, scripted by the test. */
    private class FakeConnection : FrameConnection {
        private val toAgent = Channel<Frame>(Channel.UNLIMITED)
        private val fromAgent = Channel<Frame>(Channel.UNLIMITED)
        val sent = CopyOnWriteArrayList<Frame>()

        @Volatile
        var endpoint: String? = null

        @Volatile
        var closed = false

        suspend fun next(): Frame = fromAgent.receive()

        fun push(frame: Frame) {
            toAgent.trySend(frame)
        }

        fun disconnect() {
            toAgent.close()
        }

        override suspend fun send(frame: Frame) {
            if (closed) throw IOException("closed")
            sent.add(frame)
            fromAgent.send(frame)
        }

        override suspend fun receive(): Frame? = toAgent.receiveCatching().getOrNull()

        override fun close() {
            closed = true
            toAgent.close()
        }
    }

    private class RecordingUi(private val grant: Boolean) : AgentUserInterface {
        val statuses = CopyOnWriteArrayList<AgentStatus>()
        val prompts = CopyOnWriteArrayList<ConsentPrompt>()
        val securityCode = CompletableDeferred<String>()

        override fun onStatusChanged(status: AgentStatus, detail: String?) {
            statuses.add(status)
        }

        override suspend fun requestConsent(prompt: ConsentPrompt): Boolean {
            prompts.add(prompt)
            return grant
        }

        override fun onSecurityCode(supporterName: String, code: String) {
            securityCode.complete(code)
        }

        override fun onSupportersChanged(names: List<String>) {
        }
    }
}
