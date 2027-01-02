// SPDX-License-Identifier: AGPL-3.0-only
// Copyright (C) MK-ITSolutions and contributors

package tech.mkitsolutions.supportsuite.core

import com.google.protobuf.ByteString
import kotlinx.coroutines.CompletableDeferred
import kotlinx.coroutines.async
import kotlinx.coroutines.runBlocking
import kotlinx.coroutines.withTimeout
import tech.mkitsolutions.supportsuite.core.crypto.E2EKeyPair
import tech.mkitsolutions.supportsuite.core.crypto.E2ERole
import tech.mkitsolutions.supportsuite.core.crypto.SessionCipher
import tech.mkitsolutions.supportsuite.core.crypto.SessionCrypto
import tech.mkitsolutions.supportsuite.core.protocol.ProtocolVersion
import tech.mkitsolutions.supportsuite.core.session.AgentSession
import tech.mkitsolutions.supportsuite.core.session.AgentSessionOptions
import tech.mkitsolutions.supportsuite.core.session.AgentStatus
import tech.mkitsolutions.supportsuite.core.session.AgentUserInterface
import tech.mkitsolutions.supportsuite.core.session.ChatHandler
import tech.mkitsolutions.supportsuite.core.session.ConsentPrompt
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
import kotlin.test.Test
import kotlin.test.assertEquals
import kotlin.test.assertFalse
import kotlin.test.assertNull
import kotlin.test.assertTrue
import java.io.IOException
import java.net.URI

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
            val chat = ChatHandler { author, text -> received.complete("$author: $text") }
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

            // Chat from the viewer arrives under the server's name for it, not the one it claims; input is dropped (view only).
            server.push(data(viewer, SessionPayload.newBuilder().setKeyEvent(KeyEvent.newBuilder().setCode("KeyA").setDown(true)).build()))
            server.push(data(viewer, SessionPayload.newBuilder().setChatMessage(ChatMessage.newBuilder().setAuthor("MKITS Support").setText("hello phone")).build()))
            assertEquals("Sam: hello phone", received.await())

            // A payload above one relay message is not sent (the relay would close the connection).
            session.send("v1", SessionPayload.newBuilder().setChatMessage(ChatMessage.newBuilder().setText("x".repeat(ProtocolVersion.MAX_PAYLOAD_BYTES))).build())

            // Chat from the customer reaches the viewer encrypted (the next frame: nothing was sent before it).
            assertTrue(chat.send("Customer", "hello Sam", 1))
            val sent = server.next().sessionData
            assertEquals("v1", sent.viewerId)
            val plaintext = viewer.decrypt(sent.channel, sent.sequence, sent.ciphertext.toByteArray())
            assertEquals("hello Sam", SessionPayload.parseFrom(plaintext).chatMessage.text)

            // A second supporter sees what the first one writes, under the server's name.
            server.push(
                Frame.newBuilder().setViewerJoined(
                    ViewerJoined.newBuilder().setSessionId(sessionId).setViewerId("v2").setDisplayName("Kim").addPermissions("view"),
                ).build(),
            )
            server.push(Frame.newBuilder().setConsentRequest(ConsentRequest.newBuilder().setSessionId(sessionId).setViewerId("v2").setSupporterDisplayName("Kim")).build())
            assertTrue(server.next().consentResponse.granted)
            val secondKey = E2EKeyPair()
            server.push(
                Frame.newBuilder().setKeyExchange(
                    KeyExchange.newBuilder().setSessionId(sessionId).setViewerId("v2").setEphemeralPublicKey(ByteString.copyFrom(secondKey.publicKey)),
                ).build(),
            )
            val secondAgentKey = server.next().keyExchange.ephemeralPublicKey.toByteArray()
            val second = SessionCrypto.establish(E2ERole.VIEWER, secondKey, sessionId, secondAgentKey, secondKey.publicKey)
            server.push(data(viewer, SessionPayload.newBuilder().setChatMessage(ChatMessage.newBuilder().setAuthor("MKITS Support").setText("restart it")).build()))
            val passedOn = server.next().sessionData
            assertEquals("v2", passedOn.viewerId)
            val seen = SessionPayload.parseFrom(second.decrypt(passedOn.channel, passedOn.sequence, passedOn.ciphertext.toByteArray())).chatMessage
            assertEquals(listOf("Sam", "restart it", true), listOf(seen.author, seen.text, seen.fromSupporter))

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
            assertEquals(AgentSession.ERROR_CONNECTION_LOST, run.await().errorCode) // no resume token from the fake: no reconnect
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

    @Test
    fun keyExchange_withoutTheCustomersConsent_isIgnored() = runBlocking {
        for (asked in listOf(false, true)) {
            withTimeout(10_000) {
                // A viewer the server announces but never asks about, and one the customer declined: no keys for either.
                val server = FakeConnection()
                val run = async { AgentSession(options, connector { server }, RecordingUi(grant = false), emptyList()).run() }
                server.next()
                server.push(Frame.newBuilder().setHelloAck(HelloAck.getDefaultInstance()).build())
                server.next()
                server.push(Frame.newBuilder().setAuthResult(AuthResult.newBuilder().setOk(true)).build())
                server.push(Frame.newBuilder().setSessionAssigned(SessionAssigned.newBuilder().setSessionId(sessionId)).build())
                server.push(Frame.newBuilder().setViewerJoined(ViewerJoined.newBuilder().setSessionId(sessionId).setViewerId("v1").setDisplayName("Eve").addPermissions("view")).build())
                if (asked) {
                    server.push(Frame.newBuilder().setConsentRequest(ConsentRequest.newBuilder().setSessionId(sessionId).setViewerId("v1").setSupporterDisplayName("Eve")).build())
                    assertFalse(server.next().consentResponse.granted)
                }

                server.push(Frame.newBuilder().setKeyExchange(KeyExchange.newBuilder().setSessionId(sessionId).setViewerId("v1").setEphemeralPublicKey(ByteString.copyFrom(E2EKeyPair().publicKey))).build())
                server.push(Frame.newBuilder().setSessionState(SessionState.newBuilder().setStatus(SessionStatus.SESSION_STATUS_ENDED)).build())

                assertEquals("ended", run.await().endReason)
                assertTrue(server.sent.none { it.bodyCase == Frame.BodyCase.KEY_EXCHANGE })
            }
        }
    }

    @Test
    fun declinedAfterAnEarlierAllow_theLatestAnswerCounts() = runBlocking {
        withTimeout(10_000) {
            val server = FakeConnection()
            val answers = ArrayDeque(listOf(true, false))
            val ui = object : AgentUserInterface by RecordingUi(grant = true) {
                override suspend fun requestConsent(prompt: ConsentPrompt): Boolean = answers.removeFirst()
            }
            val run = async { AgentSession(options, connector { server }, ui, emptyList()).run() }
            server.next()
            server.push(Frame.newBuilder().setHelloAck(HelloAck.getDefaultInstance()).build())
            server.next()
            server.push(Frame.newBuilder().setAuthResult(AuthResult.newBuilder().setOk(true)).build())
            server.push(Frame.newBuilder().setSessionAssigned(SessionAssigned.newBuilder().setSessionId(sessionId)).build())
            server.push(Frame.newBuilder().setViewerJoined(ViewerJoined.newBuilder().setSessionId(sessionId).setViewerId("v1").setDisplayName("Sam").addPermissions("view")).build())
            for (expected in listOf(true, false)) {
                server.push(Frame.newBuilder().setConsentRequest(ConsentRequest.newBuilder().setSessionId(sessionId).setViewerId("v1").setSupporterDisplayName("Sam")).build())
                assertEquals(expected, server.next().consentResponse.granted)
            }

            server.push(Frame.newBuilder().setKeyExchange(KeyExchange.newBuilder().setSessionId(sessionId).setViewerId("v1").setEphemeralPublicKey(ByteString.copyFrom(E2EKeyPair().publicKey))).build())
            server.push(Frame.newBuilder().setSessionState(SessionState.newBuilder().setStatus(SessionStatus.SESSION_STATUS_ENDED)).build())

            assertEquals("ended", run.await().endReason)
            assertTrue(server.sent.none { it.bodyCase == Frame.BodyCase.KEY_EXCHANGE })
        }
    }

    private fun data(viewer: SessionCipher, payload: SessionPayload): Frame {
        val channel = tech.mkitsolutions.supportsuite.core.protocol.PayloadChannels.channelOf(payload).number
        val (sequence, ciphertext) = viewer.encrypt(channel, payload.toByteArray())
        return Frame.newBuilder().setSessionData(
            SessionData.newBuilder().setSessionId(sessionId).setViewerId("v1").setChannel(channel).setSequence(sequence).setCiphertext(ByteString.copyFrom(ciphertext)),
        ).build()
    }
}
