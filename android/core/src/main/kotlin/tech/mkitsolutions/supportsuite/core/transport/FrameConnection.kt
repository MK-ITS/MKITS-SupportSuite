// SPDX-License-Identifier: AGPL-3.0-only
// Copyright (C) MK-ITSolutions and contributors

package tech.mkitsolutions.supportsuite.core.transport

import tech.mkitsolutions.supportsuite.protocol.v0.Frame
import java.io.IOException

/** One WebSocket connection carrying one [Frame] per binary message (docs/protocol.md §1). */
interface FrameConnection {
    /** Sends a frame; throws [IOException] when the connection is gone. Safe to call from several coroutines. */
    suspend fun send(frame: Frame)

    /** The next frame, or `null` when the connection closed. Malformed or oversized messages are skipped. */
    suspend fun receive(): Frame?

    /** Closes the connection (normal closure). */
    fun close()
}

/** Opens [FrameConnection]s (OkHttp in production, a scripted fake in tests). */
interface FrameConnector {
    /** Connects to [endpoint] (`wss://host/ws/agent`); throws [IOException] if that fails. */
    suspend fun connect(endpoint: String): FrameConnection
}
