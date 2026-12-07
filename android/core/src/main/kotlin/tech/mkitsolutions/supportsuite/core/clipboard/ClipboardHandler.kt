// SPDX-License-Identifier: AGPL-3.0-only
// Copyright (C) MK-ITSolutions and contributors

package tech.mkitsolutions.supportsuite.core.clipboard

import tech.mkitsolutions.supportsuite.core.session.ChannelHandler
import tech.mkitsolutions.supportsuite.core.session.SessionContext
import tech.mkitsolutions.supportsuite.protocol.v0.ClipboardText
import tech.mkitsolutions.supportsuite.protocol.v0.SessionPayload

/**
 * Clipboard text both ways (`ClipboardHandler` in the C# agent core). Text from a supporter goes onto the phone's
 * clipboard. The other way only on the customer's request ([send]): Android lets an app read the clipboard only while
 * it is in front, so nothing is polled – the phone's clipboard is never read behind the customer's back.
 */
class ClipboardHandler(private val setText: (String) -> Unit) : ChannelHandler {
    @Volatile
    private var context: SessionContext? = null

    override suspend fun onViewerReady(context: SessionContext, viewerId: String) {
        this.context = context
    }

    override suspend fun handle(context: SessionContext, viewerId: String, payload: SessionPayload) {
        this.context = context
        if (payload.bodyCase == SessionPayload.BodyCase.CLIPBOARD_TEXT && payload.clipboardText.text.length <= MAX_TEXT_LENGTH) {
            setText(payload.clipboardText.text)
        }
    }

    /** Sends [text] to every supporter allowed to use the clipboard; `false` if there is none or the text is unusable. */
    suspend fun send(text: String): Boolean {
        val target = context ?: return false
        if (text.isEmpty() || text.length > MAX_TEXT_LENGTH) {
            return false
        }

        val payload = SessionPayload.newBuilder().setClipboardText(ClipboardText.newBuilder().setText(text)).build()
        if (target.recipientsOf(payload).isEmpty()) {
            return false
        }

        target.send(null, payload)
        return true
    }

    companion object {
        /** Protocol limit (docs/protocol.md §5). */
        const val MAX_TEXT_LENGTH = 1024 * 1024
    }
}
