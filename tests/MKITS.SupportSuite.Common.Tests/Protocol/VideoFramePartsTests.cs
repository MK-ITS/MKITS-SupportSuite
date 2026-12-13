// SPDX-License-Identifier: AGPL-3.0-only
// Copyright (C) MK-ITSolutions and contributors

using Google.Protobuf;
using MKITS.SupportSuite.Common.Protocol;
using MKITS.SupportSuite.Common.Protocol.V0;

namespace MKITS.SupportSuite.Common.Tests.Protocol;

public sealed class VideoFramePartsTests
{
    [Fact]
    public void Split_SmallFrame_IsSentAsItIs()
    {
        var frame = Frame(1, 1000);

        var parts = VideoFrameParts.Split(frame);

        Assert.Same(frame, Assert.Single(parts));
        Assert.Equal(0u, frame.PartCount);
    }

    [Fact]
    public void Split_LargeFrame_FitsIntoMessages_AndJoinsAgain()
    {
        var frame = Frame(7, (3 * VideoFrameParts.MaxPartSize) + 1);

        var parts = VideoFrameParts.Split(frame);

        Assert.Equal(4, parts.Count);
        Assert.All(parts, p => Assert.True(new SessionPayload { VideoFrame = p }.CalculateSize() <= FrameCodec.MaxPayloadSize));
        var assembler = new VideoFrameAssembler();
        Assert.All(parts.Take(3), p => Assert.Null(assembler.Add(p)));
        var whole = assembler.Add(parts[3]);
        Assert.NotNull(whole);
        Assert.True(frame.Data.Span.SequenceEqual(whole.Data.Span));
        Assert.Equal(7UL, whole.FrameSequence);
        Assert.Equal(0u, whole.PartCount);
        Assert.Equal(frame.Width, whole.Width);
    }

    [Fact]
    public void Split_LargerThanAllParts_ReturnsNothing()
    {
        Assert.Empty(VideoFrameParts.Split(Frame(1, (VideoFrameParts.MaxParts * VideoFrameParts.MaxPartSize) + 1)));
    }

    [Fact]
    public void Assembler_MissingPart_DropsTheFrame_AndTakesTheNextOne()
    {
        var first = VideoFrameParts.Split(Frame(1, 2 * VideoFrameParts.MaxPartSize));
        var second = VideoFrameParts.Split(Frame(2, 2 * VideoFrameParts.MaxPartSize));
        var assembler = new VideoFrameAssembler();

        Assert.Null(assembler.Add(first[0]));
        Assert.Null(assembler.Add(second[1])); // part 1 of another frame: the first one is incomplete
        Assert.Null(assembler.Add(first[1])); // too late, already dropped
        Assert.Null(assembler.Add(second[0]));
        Assert.Equal(2UL, assembler.Add(second[1])?.FrameSequence);
    }

    [Fact]
    public void Assembler_WholeFrame_InterruptsAPartialOne()
    {
        var parts = VideoFrameParts.Split(Frame(1, 2 * VideoFrameParts.MaxPartSize));
        var assembler = new VideoFrameAssembler();

        Assert.Null(assembler.Add(parts[0]));
        Assert.Equal(2UL, assembler.Add(Frame(2, 10))?.FrameSequence);
        Assert.Null(assembler.Add(parts[1]));
    }

    [Theory]
    [InlineData(0u, VideoFrameParts.MaxParts + 1, 10)] // too many parts
    [InlineData(2u, 2, 10)] // part beyond the count
    [InlineData(0u, 2, VideoFrameParts.MaxPartSize + 1)] // part too large
    public void Assembler_HostileParts_AreDropped(uint part, int count, int size)
    {
        var frame = Frame(1, size);
        frame.Part = part;
        frame.PartCount = (uint)count;

        Assert.Null(new VideoFrameAssembler().Add(frame));
    }

    private static VideoFrame Frame(ulong sequence, int size)
    {
        var data = new byte[size];
        for (var i = 0; i < size; i += 4096)
        {
            data[i] = (byte)(i / 4096);
        }

        return new VideoFrame { MonitorId = 1, Codec = VideoCodec.Jpeg, Keyframe = true, Width = 3840, Height = 2160, FrameSequence = sequence, Data = ByteString.CopyFrom(data) };
    }
}
