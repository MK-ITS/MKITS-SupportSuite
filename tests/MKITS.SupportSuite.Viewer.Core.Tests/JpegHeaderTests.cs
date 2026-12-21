// SPDX-License-Identifier: AGPL-3.0-only
// Copyright (C) MK-ITSolutions and contributors

using MKITS.SupportSuite.Viewer.Core.Display;

namespace MKITS.SupportSuite.Viewer.Core.Tests;

public sealed class JpegHeaderTests
{
    /// <summary>SOI, an APP0 segment, a fill byte, then SOF0 with the given size.</summary>
    private static byte[] Header(int width, int height, byte startOfFrame = 0xC0) =>
    [
        0xFF, 0xD8,
        0xFF, 0xE0, 0x00, 0x06, (byte)'J', (byte)'F', (byte)'I', (byte)'F',
        0xFF, 0xFF, startOfFrame, 0x00, 0x0B, 0x08,
        (byte)(height >> 8), (byte)height, (byte)(width >> 8), (byte)width,
        0x01, 0x01, 0x11, 0x00,
    ];

    [Theory]
    [InlineData(1920, 1080, 0xC0)]
    [InlineData(7680, 4320, 0xC2)] // progressive
    [InlineData(16384, 4096, 0xC0)] // exactly the limits
    public void TryReadSize_ReadsTheFrameHeader(int width, int height, int startOfFrame)
    {
        var header = Header(width, height, (byte)startOfFrame);
        Assert.True(JpegHeader.TryReadSize(header, out var w, out var h));
        Assert.Equal((width, height), (w, h));
        Assert.True(JpegHeader.IsAcceptable(header));
    }

    [Theory]
    [InlineData(65535, 65535)] // a decompression bomb: 16 GiB decoded
    [InlineData(16385, 100)] // longer than any side
    [InlineData(16384, 4097)] // more pixels than the limit
    [InlineData(100, 0)] // height defined later (DNL)
    public void IsAcceptable_TooLargeOrNoSize_IsFalse(int width, int height)
    {
        Assert.False(JpegHeader.IsAcceptable(Header(width, height)));
    }

    [Fact]
    public void TryReadSize_BrokenInput_IsFalse()
    {
        Assert.False(JpegHeader.TryReadSize([], out _, out _));
        Assert.False(JpegHeader.TryReadSize([0x89, 0x50, 0x4E, 0x47], out _, out _)); // PNG
        Assert.False(JpegHeader.TryReadSize(Header(10, 10).AsSpan(0, 12), out _, out _)); // cut inside the frame header
        Assert.False(JpegHeader.TryReadSize([0xFF, 0xD8, 0xFF, 0xDA, 0x00, 0x02], out _, out _)); // scan before frame
        Assert.False(JpegHeader.TryReadSize([0xFF, 0xD8, 0xFF, 0xE0, 0x00, 0x01], out _, out _)); // impossible length
    }
}
