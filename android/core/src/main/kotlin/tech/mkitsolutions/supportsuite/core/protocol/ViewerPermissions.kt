// SPDX-License-Identifier: AGPL-3.0-only
// Copyright (C) MK-ITSolutions and contributors

package tech.mkitsolutions.supportsuite.core.protocol

import tech.mkitsolutions.supportsuite.protocol.v0.Channel

/** What a viewer may do (`ViewerJoined.permissions`) – mirrors `Common/Protocol/ChannelPermissions.cs`. */
enum class ViewerPermission(val wireName: String) {
    VIEW("view"),
    CONTROL("control"),
    FILES("files"),
    SHELL("shell"),
    CLIPBOARD("clipboard"),
    SHELL_ADMIN("shell_admin"),
    ;

    companion object {
        val ALL: Set<ViewerPermission> = entries.toSet()

        /** Unknown names are ignored; servers before protocol 0.3 send none, which means full rights (ad-hoc). */
        fun parse(names: List<String>): Set<ViewerPermission> =
            if (names.isEmpty()) ALL else entries.filter { it.wireName in names }.toSet()

        /** The permission a payload on [channel] needs; unknown channels need every permission (never granted by accident). */
        fun requiredFor(channel: Int): Set<ViewerPermission> = when (Channel.forNumber(channel)) {
            Channel.CHANNEL_VIDEO, Channel.CHANNEL_DISPLAY, Channel.CHANNEL_CHAT -> setOf(VIEW)
            Channel.CHANNEL_INPUT -> setOf(CONTROL)
            Channel.CHANNEL_CLIPBOARD -> setOf(CLIPBOARD)
            Channel.CHANNEL_FILE -> setOf(FILES)
            Channel.CHANNEL_SHELL -> setOf(SHELL)
            else -> ALL
        }
    }
}
