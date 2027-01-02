// SPDX-License-Identifier: AGPL-3.0-only
// Copyright (C) MK-ITSolutions and contributors

package tech.mkitsolutions.supportsuite.core.protocol

import tech.mkitsolutions.supportsuite.protocol.v0.Channel
import tech.mkitsolutions.supportsuite.protocol.v0.SessionPayload
import tech.mkitsolutions.supportsuite.protocol.v0.SessionPayload.BodyCase

/** The channel each payload belongs to (docs/protocol.md §5) – mirrors `Common/Protocol/PayloadChannels.cs`. */
object PayloadChannels {
    fun channelOf(payload: SessionPayload): Channel = when (payload.bodyCase) {
        BodyCase.VIDEO_FRAME -> Channel.CHANNEL_VIDEO
        BodyCase.POINTER_EVENT, BodyCase.KEY_EVENT, BodyCase.SPECIAL_KEY -> Channel.CHANNEL_INPUT
        BodyCase.MONITOR_LIST, BodyCase.SELECT_MONITOR, BodyCase.QUALITY_SETTINGS, BodyCase.FRAME_ACK -> Channel.CHANNEL_DISPLAY
        BodyCase.CLIPBOARD_TEXT -> Channel.CHANNEL_CLIPBOARD
        BodyCase.FILE_OFFER, BodyCase.FILE_DECISION, BodyCase.FILE_CHUNK, BodyCase.FILE_COMPLETE, BodyCase.FILE_CANCEL,
        BodyCase.FILE_ACK -> Channel.CHANNEL_FILE
        BodyCase.CHAT_MESSAGE, BodyCase.CHAT_NOT_SHOWN -> Channel.CHANNEL_CHAT
        BodyCase.SHELL_OPEN, BodyCase.SHELL_DATA, BodyCase.SHELL_RESIZE, BodyCase.SHELL_EXIT, BodyCase.SHELL_ACK -> Channel.CHANNEL_SHELL
        else -> Channel.CHANNEL_UNSPECIFIED
    }

    /** `true` if [payload] really belongs to the channel it arrived on (a payload must not change its channel). */
    fun matches(channel: Int, payload: SessionPayload): Boolean = channel != 0 && channelOf(payload).number == channel
}
