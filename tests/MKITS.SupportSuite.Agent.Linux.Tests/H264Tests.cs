// SPDX-License-Identifier: AGPL-3.0-only
// Copyright (C) MK-ITSolutions and contributors

using MKITS.SupportSuite.Agent.Core.Features;
using MKITS.SupportSuite.Agent.Linux.Platform;
using MKITS.SupportSuite.Common.Protocol.V0;

namespace MKITS.SupportSuite.Agent.Linux.Tests;

/// <summary>
/// H.264 through GStreamer (ADR-0030). The encoder tests need GStreamer with x264enc or openh264enc; CI installs them
/// and requires them there, elsewhere the tests pass without checking anything when no encoder is installed.
/// </summary>
[Collection(XvfbGroup.Name)]
public sealed class H264Tests(XvfbFixture xvfb)
{
    [Fact]
    public void Pipeline_ContainsOnlyTheGivenNumbersAndElements()
    {
        var description = GStreamerH264Encoder.Describe(GStreamerH264Encoder.Candidates[0].Settings, 1920, 1080, bgrx: true, 4_000_000);

        Assert.StartsWith("appsrc name=src ", description, StringComparison.Ordinal);
        Assert.Contains("caps=\"video/x-raw,format=BGRx,width=1920,height=1080,framerate=30/1\"", description, StringComparison.Ordinal);
        Assert.Contains("x264enc ", description, StringComparison.Ordinal);
        Assert.Contains("bitrate=4000 ", description, StringComparison.Ordinal); // x264enc takes kbit/s
        Assert.EndsWith("appsink name=sink sync=false async=false max-buffers=8", description, StringComparison.Ordinal);
        Assert.Contains("bitrate=4000000 ", GStreamerH264Encoder.Describe(GStreamerH264Encoder.Candidates[1].Settings, 64, 64, false, 4_000_000) + " ", StringComparison.Ordinal);
    }

    [Theory]
    [InlineData(1920, 1080, 60, 4_147_200)]
    [InlineData(1920, 1080, 90, 8_294_400)]
    [InlineData(320, 200, 60, 500_000)]
    [InlineData(8192, 8192, 90, 40_000_000)]
    public void Bitrate_MatchesTheWindowsBudget(int width, int height, int quality, int expected) =>
        Assert.Equal(expected, H264Streams.Bitrate(width, height, quality));

    [Fact]
    public void X11Source_StreamsH264_KeyframeFirst_ThenDeltaFrames()
    {
        if (!EncoderPresent())
        {
            return;
        }

        using var screen = new X11ScreenSource(xvfb.RequireDisplay());
        var monitor = Assert.Single(screen.GetMonitors());

        var first = screen.CaptureStream(monitor.Id, "viewer-1", VideoCodec.H264, 60, keyframe: true, CancellationToken.None);
        var second = screen.CaptureStream(monitor.Id, "viewer-1", VideoCodec.H264, 60, keyframe: false, CancellationToken.None);
        var forced = screen.CaptureStream(monitor.Id, "viewer-1", VideoCodec.H264, 60, keyframe: true, CancellationToken.None);
        var otherViewer = screen.CaptureStream(monitor.Id, "viewer-2", VideoCodec.H264, 60, keyframe: false, CancellationToken.None);
        screen.ReleaseStream("viewer-1");
        screen.ReleaseStream("viewer-2");

        Assert.Contains(VideoCodec.H264, screen.StreamCodecs);
        Assert.NotNull(first);
        Assert.Equal((VideoCodec.H264, 1280, 800, true), (first.Codec, first.Width, first.Height, first.Keyframe));
        Assert.True(first.Data[0] == 0 && first.Data[1] == 0); // Annex B start code
        Assert.NotNull(second);
        Assert.False(second.Keyframe);
        Assert.True(second.Data.Length < first.Data.Length); // unchanged screen: a tiny delta frame
        Assert.True(forced!.Keyframe);
        Assert.True(otherViewer!.Keyframe); // a new stream starts with a keyframe even without asking
        Assert.Null(screen.CaptureStream(monitor.Id, "viewer-1", VideoCodec.Jpeg, 60, keyframe: true, CancellationToken.None));
    }

    [Fact]
    public unsafe void Streams_OddSizesAndStride_AreCropped_AndChangesRestartWithAKeyframe()
    {
        if (!EncoderPresent())
        {
            return;
        }

        const int Width = 63;
        const int Height = 47;
        const int Stride = 300; // more than 63 * 4
        var pixels = new byte[Stride * Height];
        using var streams = new H264Streams();
        fixed (byte* frame = pixels)
        {
            var first = streams.Encode("v", (nint)frame, Width, Height, Stride, bgrx: true, 60, keyframe: false);
            var same = streams.Encode("v", (nint)frame, Width, Height, Stride, bgrx: true, 60, keyframe: false);
            var newQuality = streams.Encode("v", (nint)frame, Width, Height, Stride, bgrx: true, 90, keyframe: false);
            var rgbx = streams.Encode("v", (nint)frame, Width, Height, Stride, bgrx: false, 90, keyframe: false);

            Assert.Equal((62, 46, true), (first!.Width, first.Height, first.Keyframe));
            Assert.False(same!.Keyframe);
            Assert.True(newQuality!.Keyframe);
            Assert.True(rgbx!.Keyframe);
            Assert.Null(streams.Encode("v", (nint)frame, 1, 1, 4, bgrx: true, 60, keyframe: false)); // nothing left after cropping
        }
    }

    [Fact]
    public void Streams_SizeTheEncoderCannotDo_GetsJpegAfterAFewTries()
    {
        var created = 0;
        using var streams = new H264Streams((_, _, _, _) =>
        {
            created++;
            throw new InvalidOperationException("The H.264 pipeline could not be built."); // e.g. beyond openh264's limits
        });
        var jpeg = new EncodedFrame(VideoCodec.Jpeg, 64, 48, [0xFF, 0xD8], Keyframe: true);

        for (var i = 0; i < H264Streams.MaxEncoderRefusals; i++)
        {
            Assert.Null(streams.Encode("v", 1, 64, 48, 256, bgrx: true, 60, keyframe: true, () => jpeg));
        }

        Assert.Same(jpeg, streams.Encode("v", 1, 64, 48, 256, bgrx: true, 60, keyframe: true, () => jpeg));
        Assert.Equal(H264Streams.MaxEncoderRefusals, created); // not tried again for this size
    }

    /// <summary>On CI the encoder must be there (the workflow installs it); elsewhere its absence skips the test.</summary>
    private static bool EncoderPresent()
    {
        if (GStreamerH264Encoder.IsAvailable)
        {
            return true;
        }

        Assert.NotEqual("true", Environment.GetEnvironmentVariable("GITHUB_ACTIONS"));
        return false;
    }
}
