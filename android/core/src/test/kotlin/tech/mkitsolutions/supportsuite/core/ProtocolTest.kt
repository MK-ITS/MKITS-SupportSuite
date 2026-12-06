// SPDX-License-Identifier: AGPL-3.0-only
// Copyright (C) MK-ITSolutions and contributors

package tech.mkitsolutions.supportsuite.core

import tech.mkitsolutions.supportsuite.core.protocol.PayloadChannels
import tech.mkitsolutions.supportsuite.core.protocol.ViewerPermission
import tech.mkitsolutions.supportsuite.core.session.AgentSession
import tech.mkitsolutions.supportsuite.protocol.v0.Channel
import tech.mkitsolutions.supportsuite.protocol.v0.ChatMessage
import tech.mkitsolutions.supportsuite.protocol.v0.KeyEvent
import tech.mkitsolutions.supportsuite.protocol.v0.SessionPayload
import java.net.URI
import kotlin.test.Test
import kotlin.test.assertEquals
import kotlin.test.assertFailsWith
import kotlin.test.assertFalse
import kotlin.test.assertTrue

class ProtocolTest {
    @Test
    fun payloadChannels_matchTheCSharpMapping() {
        val chat = SessionPayload.newBuilder().setChatMessage(ChatMessage.newBuilder().setText("hi")).build()
        val key = SessionPayload.newBuilder().setKeyEvent(KeyEvent.newBuilder().setCode("KeyA")).build()

        assertEquals(Channel.CHANNEL_CHAT, PayloadChannels.channelOf(chat))
        assertEquals(Channel.CHANNEL_INPUT, PayloadChannels.channelOf(key))
        assertTrue(PayloadChannels.matches(Channel.CHANNEL_CHAT_VALUE, chat))
        assertFalse(PayloadChannels.matches(Channel.CHANNEL_VIDEO_VALUE, chat))
        assertFalse(PayloadChannels.matches(0, SessionPayload.getDefaultInstance()))
    }

    @Test
    fun permissions_parseAndRequirement() {
        assertEquals(ViewerPermission.ALL, ViewerPermission.parse(emptyList()))
        assertEquals(setOf(ViewerPermission.VIEW, ViewerPermission.FILES), ViewerPermission.parse(listOf("view", "files", "unknown")))
        assertEquals(setOf(ViewerPermission.CONTROL), ViewerPermission.requiredFor(Channel.CHANNEL_INPUT_VALUE))
        assertEquals(ViewerPermission.ALL, ViewerPermission.requiredFor(99))
    }

    @Test
    fun agentEndpoint_usesOnlyTheOrigin() {
        assertEquals("wss://support.example.com/ws/agent", AgentSession.agentEndpoint(URI("https://support.example.com/some/path?x=1")))
        assertEquals("wss://support.example.com:8443/ws/agent", AgentSession.agentEndpoint(URI("https://support.example.com:8443")))
        assertEquals("ws://localhost:5080/ws/agent", AgentSession.agentEndpoint(URI("http://localhost:5080")))
        assertFailsWith<IllegalArgumentException> { AgentSession.agentEndpoint(URI("ftp://support.example.com")) }
    }
}
