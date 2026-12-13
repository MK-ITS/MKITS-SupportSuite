// SPDX-License-Identifier: AGPL-3.0-only
// Copyright (C) MK-ITSolutions and contributors

package tech.mkitsolutions.supportsuite.core.protocol

import tech.mkitsolutions.supportsuite.protocol.v0.VideoFrame

/**
 * Video frames larger than one relay message travel in parts (docs/protocol.md §5) – mirrors
 * `src/Common/.../Protocol/VideoFrameParts.cs`; the viewers join them again.
 */
object VideoFrameParts {
    /** Image bytes per part: with the frame's other fields it stays well below [ProtocolVersion.MAX_PAYLOAD_BYTES]. */
    const val MAX_PART_SIZE = 768 * 1024

    /** Most parts per frame (24 MiB): what a viewer is prepared to hold for one frame. */
    const val MAX_PARTS = 32

    /** The frame itself if it fits into one message, otherwise its parts in order; empty if it needs more than [MAX_PARTS]. */
    fun split(frame: VideoFrame): List<VideoFrame> {
        val size = frame.data.size()
        if (size <= MAX_PART_SIZE) {
            return listOf(frame)
        }

        val count = (size + MAX_PART_SIZE - 1) / MAX_PART_SIZE
        if (count > MAX_PARTS) {
            return emptyList()
        }

        return (0 until count).map { index ->
            val offset = index * MAX_PART_SIZE
            // ByteString.substring shares the original's bytes instead of copying them.
            frame.toBuilder()
                .setData(frame.data.substring(offset, minOf(size, offset + MAX_PART_SIZE)))
                .setPart(index)
                .setPartCount(count)
                .build()
        }
    }
}
