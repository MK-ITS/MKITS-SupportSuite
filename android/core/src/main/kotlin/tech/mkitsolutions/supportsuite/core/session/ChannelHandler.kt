// SPDX-License-Identifier: AGPL-3.0-only
// Copyright (C) MK-ITSolutions and contributors

package tech.mkitsolutions.supportsuite.core.session

import tech.mkitsolutions.supportsuite.protocol.v0.SessionPayload

/** What a feature handler can do with the session (`ISessionContext` in the C# agent core). */
interface SessionContext {
    /** Encrypts and sends a payload to one viewer, or to every ready viewer allowed to receive it when [viewerId] is `null`. */
    suspend fun send(viewerId: String?, payload: SessionPayload)

    /** The ready viewers that may receive [payload] (keys exchanged, permission for its channel). */
    fun recipientsOf(payload: SessionPayload): List<String> = emptyList()

    /**
     * The viewer's name as the server reported it (`ViewerJoined.display_name`, from the supporter's account), or `null`
     * if unknown. Names a viewer puts into its own payloads are claims; this one is not.
     */
    fun displayNameOf(viewerId: String): String? = null
}

/** A feature (chat, later screen, input, files): gets the decrypted payloads of its channels. */
interface ChannelHandler {
    /** A payload from [viewerId] that passed decryption, the channel check and the viewer's permissions. */
    suspend fun handle(context: SessionContext, viewerId: String, payload: SessionPayload)

    /** The key exchange with [viewerId] finished; the handler may start sending (e.g. the monitor list). */
    suspend fun onViewerReady(context: SessionContext, viewerId: String) {
    }

    /** [viewerId] left or its keys are gone. */
    fun onViewerGone(viewerId: String) {
    }
}
