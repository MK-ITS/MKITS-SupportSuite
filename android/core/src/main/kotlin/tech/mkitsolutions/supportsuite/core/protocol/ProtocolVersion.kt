// SPDX-License-Identifier: AGPL-3.0-only
// Copyright (C) MK-ITSolutions and contributors

package tech.mkitsolutions.supportsuite.core.protocol

/** Protocol version this agent speaks (`src/Common/.../Protocol/ProtocolVersion.cs`, docs/protocol.md §2). */
object ProtocolVersion {
    const val MAJOR = 0
    const val MINOR = 10

    /** WebSocket sub-protocol of every connection. */
    const val SUB_PROTOCOL = "mkits.v0"

    /** Largest accepted frame (docs/protocol.md §1). */
    const val MAX_FRAME_BYTES = 1024 * 1024

    /**
     * Largest serialized `SessionPayload` sent: with encryption and envelope it stays below [MAX_FRAME_BYTES]. A larger
     * one would make the relay close the connection, so it is dropped (video frames are split before, [VideoFrameParts]).
     */
    const val MAX_PAYLOAD_BYTES = MAX_FRAME_BYTES - 16 * 1024
}
