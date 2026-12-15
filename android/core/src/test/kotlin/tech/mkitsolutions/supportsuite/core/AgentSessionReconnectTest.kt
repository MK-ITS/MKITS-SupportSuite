// SPDX-License-Identifier: AGPL-3.0-only
// Copyright (C) MK-ITSolutions and contributors

package tech.mkitsolutions.supportsuite.core

import com.google.protobuf.ByteString
import kotlinx.coroutines.async
import kotlinx.coroutines.awaitCancellation
import kotlinx.coroutines.CompletableDeferred
import kotlinx.coroutines.runBlocking
import kotlinx.coroutines.withTimeout
import tech.mkitsolutions.supportsuite.core.crypto.E2EKeyPair
import tech.mkitsolutions.supportsuite.core.session.AgentSession
import tech.mkitsolutions.supportsuite.core.session.AgentSessionOptions
import tech.mkitsolutions.supportsuite.core.session.AgentStatus
import tech.mkitsolutions.supportsuite.core.session.AgentUserInterface
import tech.mkitsolutions.supportsuite.core.session.ConsentPrompt
import tech.mkitsolutions.supportsuite.protocol.v0.AuthResult
import tech.mkitsolutions.supportsuite.protocol.v0.ConsentRequest
import tech.mkitsolutions.supportsuite.protocol.v0.Error
import tech.mkitsolutions.supportsuite.protocol.v0.Frame
import tech.mkitsolutions.supportsuite.protocol.v0.HelloAck
import tech.mkitsolutions.supportsuite.protocol.v0.KeyExchange
import tech.mkitsolutions.supportsuite.protocol.v0.MachineInfo
import tech.mkitsolutions.supportsuite.protocol.v0.SessionAssigned
import tech.mkitsolutions.supportsuite.protocol.v0.SessionState
import tech.mkitsolutions.supportsuite.protocol.v0.SessionStatus
import tech.mkitsolutions.supportsuite.protocol.v0.ViewerJoined
import tech.mkitsolutions.supportsuite.protocol.v0.ViewerLeft
import java.io.IOException
import java.net.URI
import java.util.concurrent.LinkedBlockingQueue
import kotlin.test.assertEquals
import kotlin.test.assertTrue
import kotlin.test.Test

/** Reconnecting with the one-time resume token after a lost connection. */
class AgentSessionReconnectTest {
    private val sessionId = "0192f0c4-1c2d-7a3b-8000-0000000000b2"
    private val options = AgentSessionOptions(
        URI("https://support.example.com"), "123456", MachineInfo.getDefaultInstance(), "0.1.0-test",
        reconnectWindowMillis = 2_000, reconnectInitialDelayMillis = 10,
    )

    /** Connections handed out in order; when none is queued, connecting fails (server unreachable). */
    private val connections = LinkedBlockingQueue<FakeConnection>()
    private val connector = connector { connections.poll() ?: throw IOException("unreachable") }

    @Test
    fun lostConnection_isResumedWithTheToken_andTheSessionGoesOn() = runBlocking {
        withTimeout(10_000) {
            val first = FakeConnection().also { connections.add(it) }
            val ui = RecordingUi(grant = true)
            val run = async { AgentSession(options, connector, ui, emptyList()).run() }
            authenticate(first, token = "token-1")
            first.push(Frame.newBuilder().setSessionAssigned(SessionAssigned.newBuilder().setSessionId(sessionId)).build())

            val second = FakeConnection().also { connections.add(it) }
            first.disconnect()

            second.next() // hello
            second.push(Frame.newBuilder().setHelloAck(HelloAck.getDefaultInstance()).build())
            val resume = second.next().authenticate.resume
            assertEquals(sessionId, resume.sessionId)
            assertEquals("token-1", resume.token)
            second.push(Frame.newBuilder().setAuthResult(AuthResult.newBuilder().setOk(true).setResumeToken("token-2")).build())

            // A second loss uses the new token.
            val third = FakeConnection().also { connections.add(it) }
            second.disconnect()
            third.next()
            third.push(Frame.newBuilder().setHelloAck(HelloAck.getDefaultInstance()).build())
            assertEquals("token-2", third.next().authenticate.resume.token)
            third.push(Frame.newBuilder().setAuthResult(AuthResult.newBuilder().setOk(true).setResumeToken("token-3")).build())
            third.push(Frame.newBuilder().setSessionState(SessionState.newBuilder().setStatus(SessionStatus.SESSION_STATUS_ENDED).setEndReason("ended_by_supporter")).build())

            val result = run.await()
            assertEquals("ended_by_supporter", result.endReason)
            assertTrue(AgentStatus.RECONNECTING in ui.statuses)
            assertTrue(first.closed && second.closed && third.closed)
        }
    }

    @Test
    fun viewerLeavesWhileTheCustomerDecides_theQuestionClosesWithoutAnAnswer() = runBlocking {
        withTimeout(10_000) {
            val server = FakeConnection().also { connections.add(it) }
            val asked = CompletableDeferred<Unit>()
            val closed = CompletableDeferred<Unit>()
            val ui = object : AgentUserInterface {
                override fun onStatusChanged(status: AgentStatus, detail: String?) {}
                override fun onSecurityCode(supporterName: String, code: String) {}
                override fun onSupportersChanged(names: List<String>) {}
                override suspend fun requestConsent(prompt: ConsentPrompt): Boolean {
                    if (prompt.supporterName == "Again") {
                        return true
                    }
                    asked.complete(Unit)
                    try {
                        awaitCancellation()
                    } finally {
                        closed.complete(Unit) // the dialog disappears
                    }
                }
            }
            val run = async { AgentSession(options, connector, ui, emptyList()).run() }
            authenticate(server, token = "token-1")
            server.push(Frame.newBuilder().setSessionAssigned(SessionAssigned.newBuilder().setSessionId(sessionId)).build())
            server.push(Frame.newBuilder().setConsentRequest(ConsentRequest.newBuilder().setSessionId(sessionId).setViewerId("v1").setSupporterDisplayName("Sam")).build())
            asked.await()

            // The supporter's connection dropped while the customer was deciding: the question closes unanswered.
            server.push(Frame.newBuilder().setViewerLeft(ViewerLeft.newBuilder().setSessionId(sessionId).setViewerId("v1")).build())
            closed.await()
            server.push(Frame.newBuilder().setConsentRequest(ConsentRequest.newBuilder().setSessionId(sessionId).setViewerId("v2").setSupporterDisplayName("Again")).build())
            val answer = server.next()
            assertEquals("v2", answer.consentResponse.viewerId) // nothing was answered for v1 before it

            server.push(Frame.newBuilder().setSessionState(SessionState.newBuilder().setStatus(SessionStatus.SESSION_STATUS_ENDED).setEndReason("ended_by_supporter")).build())
            assertEquals("ended_by_supporter", run.await().endReason)
        }
    }

    @Test
    fun silentConnection_countsAsLost_andIsResumed() = runBlocking {
        withTimeout(10_000) {
            val first = FakeConnection().also { connections.add(it) }
            val ui = RecordingUi(grant = true)
            val run = async { AgentSession(options.copy(idleTimeoutMillis = 200), connector, ui, emptyList()).run() }
            authenticate(first, token = "token-1")
            first.push(Frame.newBuilder().setSessionAssigned(SessionAssigned.newBuilder().setSessionId(sessionId)).build())

            // The first connection stays open but silent (a dead NAT mapping): no disconnect, no frames.
            val second = FakeConnection().also { connections.add(it) }
            second.next() // hello
            second.push(Frame.newBuilder().setHelloAck(HelloAck.getDefaultInstance()).build())
            assertEquals("token-1", second.next().authenticate.resume.token)
            assertTrue(first.closed)
            second.push(Frame.newBuilder().setAuthResult(AuthResult.newBuilder().setOk(true).setResumeToken("token-2")).build())
            second.push(Frame.newBuilder().setSessionState(SessionState.newBuilder().setStatus(SessionStatus.SESSION_STATUS_ENDED).setEndReason("ended_by_supporter")).build())

            assertEquals("ended_by_supporter", run.await().endReason)
            assertTrue(AgentStatus.RECONNECTING in ui.statuses)
        }
    }

    @Test
    fun resumeRefused_endsWithTheServersError() = runBlocking {
        withTimeout(10_000) {
            val first = FakeConnection().also { connections.add(it) }
            val run = async { AgentSession(options, connector, RecordingUi(grant = true), emptyList()).run() }
            authenticate(first, token = "token-1")
            first.push(Frame.newBuilder().setSessionAssigned(SessionAssigned.newBuilder().setSessionId(sessionId)).build())

            val second = FakeConnection().also { connections.add(it) }
            first.disconnect()
            second.next()
            second.push(Frame.newBuilder().setHelloAck(HelloAck.getDefaultInstance()).build())
            second.next()
            second.push(Frame.newBuilder().setError(Error.newBuilder().setCode(AgentSession.ERROR_SESSION_ENDED)).build())

            assertEquals(AgentSession.ERROR_SESSION_ENDED, run.await().errorCode)
        }
    }

    @Test
    fun serverUnreachableForTheWholeWindow_isConnectionLost() = runBlocking {
        withTimeout(10_000) {
            val first = FakeConnection().also { connections.add(it) }
            val run = async { AgentSession(options, connector, RecordingUi(grant = true), emptyList()).run() }
            authenticate(first, token = "token-1")
            first.push(Frame.newBuilder().setSessionAssigned(SessionAssigned.newBuilder().setSessionId(sessionId)).build())
            first.disconnect() // and nothing else to connect to

            assertEquals(AgentSession.ERROR_CONNECTION_LOST, run.await().errorCode)
        }
    }

    @Test
    fun endedWhileReconnecting_isEndedByTheCustomer() = runBlocking {
        withTimeout(10_000) {
            val first = FakeConnection().also { connections.add(it) }
            val session = AgentSession(options, connector, RecordingUi(grant = true), emptyList())
            val run = async { session.run() }
            authenticate(first, token = "token-1")
            first.push(Frame.newBuilder().setSessionAssigned(SessionAssigned.newBuilder().setSessionId(sessionId)).build())
            first.disconnect()
            session.end() // the customer gives up while the app reconnects

            val result = run.await()
            assertEquals(AgentSession.REASON_ENDED_BY_CUSTOMER, result.endReason)
            assertTrue(result.succeeded)
        }
    }

    @Test
    fun afterAResume_allowedViewersReKeyWithoutAskingAgain_othersGetNoKeys() = runBlocking {
        withTimeout(10_000) {
            val first = FakeConnection().also { connections.add(it) }
            val ui = RecordingUi(grant = true)
            val run = async { AgentSession(options, connector, ui, emptyList()).run() }
            authenticate(first, token = "token-1")
            first.push(Frame.newBuilder().setSessionAssigned(SessionAssigned.newBuilder().setSessionId(sessionId)).build())
            first.push(joined("v1"))
            first.push(Frame.newBuilder().setConsentRequest(ConsentRequest.newBuilder().setSessionId(sessionId).setViewerId("v1").setSupporterDisplayName("Sam")).build())
            assertTrue(first.next().consentResponse.granted)

            val second = FakeConnection().also { connections.add(it) }
            first.disconnect()
            second.next()
            second.push(Frame.newBuilder().setHelloAck(HelloAck.getDefaultInstance()).build())
            second.next()
            second.push(Frame.newBuilder().setAuthResult(AuthResult.newBuilder().setOk(true).setResumeToken("token-2")).build())

            // The server re-announces the allowed viewer, which exchanges keys again – and slips in one nobody allowed.
            second.push(joined("v1"))
            second.push(joined("v2"))
            second.push(keyExchange("v2"))
            second.push(keyExchange("v1"))
            assertEquals("v1", second.next().keyExchange.viewerId)
            second.push(Frame.newBuilder().setSessionState(SessionState.newBuilder().setStatus(SessionStatus.SESSION_STATUS_ENDED)).build())

            run.await()
            assertEquals(1, ui.prompts.size) // asked once, before the reconnect
            assertTrue(second.sent.none { it.bodyCase == Frame.BodyCase.KEY_EXCHANGE && it.keyExchange.viewerId == "v2" })
        }
    }

    private fun joined(viewerId: String) =
        Frame.newBuilder().setViewerJoined(ViewerJoined.newBuilder().setSessionId(sessionId).setViewerId(viewerId).setDisplayName(viewerId).addPermissions("view")).build()

    private fun keyExchange(viewerId: String) =
        Frame.newBuilder().setKeyExchange(KeyExchange.newBuilder().setSessionId(sessionId).setViewerId(viewerId).setEphemeralPublicKey(ByteString.copyFrom(E2EKeyPair().publicKey))).build()

    private suspend fun authenticate(server: FakeConnection, token: String) {
        server.next() // hello
        server.push(Frame.newBuilder().setHelloAck(HelloAck.getDefaultInstance()).build())
        server.next() // authenticate with the code
        server.push(Frame.newBuilder().setAuthResult(AuthResult.newBuilder().setOk(true).setResumeToken(token)).build())
    }
}
