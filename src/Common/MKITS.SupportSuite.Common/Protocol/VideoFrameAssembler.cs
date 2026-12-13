// SPDX-License-Identifier: AGPL-3.0-only
// Copyright (C) MK-ITSolutions and contributors

using Google.Protobuf;
using MKITS.SupportSuite.Common.Protocol.V0;

namespace MKITS.SupportSuite.Common.Protocol;

/// <summary>
/// Joins the parts of video frames received from one agent (one instance per stream, not thread-safe). Parts must
/// arrive complete and in order; a frame with a missing part is dropped – the next frame shows a gap in
/// <c>frame_sequence</c>, which makes the viewer ask for a keyframe. Input from the network is checked: at most
/// <see cref="VideoFrameParts.MaxParts"/> parts of at most <see cref="VideoFrameParts.MaxPartSize"/> bytes.
/// </summary>
public sealed class VideoFrameAssembler
{
    private readonly List<ByteString> _parts = [];
    private VideoFrame? _first;

    /// <summary>The whole frame once complete (a frame that was not split is returned as it is), otherwise <c>null</c>.</summary>
    public VideoFrame? Add(VideoFrame frame)
    {
        ArgumentNullException.ThrowIfNull(frame);

        if (frame.PartCount <= 1)
        {
            Clear();
            return frame;
        }

        if (frame.PartCount > VideoFrameParts.MaxParts || frame.Part >= frame.PartCount || frame.Data.Length > VideoFrameParts.MaxPartSize)
        {
            Clear();
            return null;
        }

        if (frame.Part == 0)
        {
            Clear();
            _first = frame;
        }
        else if (_first is null || frame.FrameSequence != _first.FrameSequence || frame.PartCount != _first.PartCount || frame.Part != _parts.Count)
        {
            Clear(); // a part went missing (dropped by the relay) or arrived out of order
            return null;
        }

        _parts.Add(frame.Data);
        if (_parts.Count < _first.PartCount)
        {
            return null;
        }

        var data = new byte[_parts.Sum(p => p.Length)];
        var offset = 0;
        foreach (var part in _parts)
        {
            part.Span.CopyTo(data.AsSpan(offset));
            offset += part.Length;
        }

        var whole = _first.Clone();
        whole.Data = UnsafeByteOperations.UnsafeWrap(data);
        whole.Part = 0;
        whole.PartCount = 0;
        Clear();
        return whole;
    }

    /// <summary>Forgets a partly received frame (e.g. when the stream restarts).</summary>
    public void Clear()
    {
        _first = null;
        _parts.Clear();
    }
}
