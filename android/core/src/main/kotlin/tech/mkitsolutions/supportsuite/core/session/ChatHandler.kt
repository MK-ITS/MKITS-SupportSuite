// SPDX-License-Identifier: AGPL-3.0-only
// Copyright (C) MK-ITSolutions and contributors

package tech.mkitsolutions.supportsuite.core.session

import tech.mkitsolutions.supportsuite.protocol.v0.ChatMessage
import tech.mkitsolutions.supportsuite.protocol.v0.SessionPayload

/** Text chat between customer and supporters (docs/protocol.md §5). Texts are shown as plain text only. */
class ChatHandler(private val onMessage: (author: String, text: String) -> Unit) : ChannelHandler {
    @Volatile
    private var context: SessionContext? = null

    override suspend fun handle(context: SessionContext, viewerId: String, payload: SessionPayload) {
        this.context = context
        if (payload.bodyCase == SessionPayload.BodyCase.CHAT_MESSAGE) {
            // The server's name for this viewer: a viewer could otherwise sign as another supporter or as the app itself.
            val author = context.displayNameOf(viewerId) ?: payload.chatMessage.author
            onMessage(author.take(MAX_AUTHOR), payload.chatMessage.text.take(MAX_TEXT))
        }
    }

    override suspend fun onViewerReady(context: SessionContext, viewerId: String) {
        this.context = context
    }

    /** Sends the customer's message to every supporter; returns `false` before any supporter is connected. */
    suspend fun send(author: String, text: String, timestampMs: Long): Boolean {
        val target = context ?: return false
        val trimmed = text.trim().take(MAX_TEXT)
        if (trimmed.isEmpty()) {
            return false
        }

        val message = ChatMessage.newBuilder().setAuthor(author.take(MAX_AUTHOR)).setText(trimmed).setTimestampMs(timestampMs).build()
        target.send(null, SessionPayload.newBuilder().setChatMessage(message).build())
        return true
    }

    companion object {
        const val MAX_TEXT = 4000
        const val MAX_AUTHOR = 100
    }
}
