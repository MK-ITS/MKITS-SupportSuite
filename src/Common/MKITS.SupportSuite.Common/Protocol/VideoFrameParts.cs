// SPDX-License-Identifier: AGPL-3.0-only
// Copyright (C) MK-ITSolutions and contributors

using Google.Protobuf;
using MKITS.SupportSuite.Common.Protocol.V0;

namespace MKITS.SupportSuite.Common.Protocol;

/// <summary>
/// Video frames larger than one relay message (a 4K JPEG, a busy keyframe) travel in parts (docs/protocol.md §5):
/// <see cref="Split"/> on the agent, <see cref="VideoFrameAssembler"/> on the viewer.
/// </summary>
public static class VideoFrameParts
{
    /// <summary>Image bytes per part: with the frame's other fields it stays well below <see cref="FrameCodec.MaxPayloadSize"/>.</summary>
    public const int MaxPartSize = 768 * 1024;

    /// <summary>Most parts per frame (24 MiB): what a viewer is prepared to hold for one frame.</summary>
    public const int MaxParts = 32;

    /// <summary>
    /// The frame itself if it fits into one message, otherwise its parts in order; empty if the image is larger than
    /// <see cref="MaxParts"/> parts (no viewer would take it).
    /// </summary>
    public static IReadOnlyList<VideoFrame> Split(VideoFrame frame)
    {
        ArgumentNullException.ThrowIfNull(frame);

        var length = frame.Data.Length;
        if (length <= MaxPartSize)
        {
            return [frame];
        }

        var count = (length + MaxPartSize - 1) / MaxPartSize;
        if (count > MaxParts)
        {
            return [];
        }

        var data = frame.Data.Memory;
        var parts = new List<VideoFrame>(count);
        for (var index = 0; index < count; index++)
        {
            var offset = index * MaxPartSize;
            var part = frame.Clone();
            // ByteString is immutable: the parts share the original's memory instead of copying it.
            part.Data = UnsafeByteOperations.UnsafeWrap(data.Slice(offset, Math.Min(MaxPartSize, length - offset)));
            part.Part = (uint)index;
            part.PartCount = (uint)count;
            parts.Add(part);
        }

        return parts;
    }
}
