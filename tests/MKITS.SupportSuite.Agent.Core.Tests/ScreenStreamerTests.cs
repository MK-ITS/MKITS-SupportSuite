// SPDX-License-Identifier: AGPL-3.0-only
// Copyright (C) MK-ITSolutions and contributors

using MKITS.SupportSuite.Agent.Core.Features;
using MKITS.SupportSuite.Common.Protocol;
using MKITS.SupportSuite.Common.Protocol.V0;

namespace MKITS.SupportSuite.Agent.Core.Tests;

public sealed class ScreenStreamerTests : IAsyncDisposable
{
    private readonly FakeScreenSource _screen = new();
    private readonly ManualTime _time = new(new DateTimeOffset(2026, 10, 20, 12, 0, 0, TimeSpan.Zero));
    private readonly RecordingContext _context = new();
    private readonly ScreenStreamer _streamer;

    public ScreenStreamerTests() => _streamer = new ScreenStreamer(_screen, _time);

    public ValueTask DisposeAsync() => _streamer.DisposeAsync();

    [Fact]
    public async Task ViewerReady_SendsMonitorList()
    {
        await _streamer.OnViewerReadyAsync(_context, "v1", CancellationToken.None);

        var (viewerId, payload) = Assert.Single(_context.Sent);
        Assert.Equal("v1", viewerId);
        Assert.Equal(2, payload.MonitorList.Monitors.Count);
        Assert.True(payload.MonitorList.Monitors[0].Primary);
    }

    [Fact]
    public async Task Tick_SendsPrimaryMonitor_WithIncreasingSequence()
    {
        await _streamer.OnViewerReadyAsync(_context, "v1", CancellationToken.None);

        await TickAsync();
        await Ack("v1");
        _screen.Content++;
        await TickAsync();

        var frames = _context.Frames("v1");
        Assert.Equal([1UL, 2UL], frames.Select(f => f.FrameSequence));
        Assert.All(frames, f => Assert.Equal(1u, f.MonitorId));
        Assert.All(frames, f => Assert.Equal(VideoCodec.Jpeg, f.Codec));
    }

    [Theory]
    [InlineData(1)]
    [InlineData(-1)]
    public async Task ComputerClockIsCorrected_ThePictureGoesOn(int hours)
    {
        await _streamer.OnViewerReadyAsync(_context, "v1", CancellationToken.None);
        await TickAsync();
        await Ack("v1");

        _time.SetClock(TimeSpan.FromHours(hours));
        _screen.Content++;
        await TickAsync();

        Assert.Equal([1UL, 2UL], _context.Frames("v1").Select(f => f.FrameSequence));
    }

    [Fact]
    public async Task LargeImage_IsSentInParts_ThatJoinToTheImage()
    {
        _screen.ImageSize = (2 * VideoFrameParts.MaxPartSize) + 10;
        await _streamer.OnViewerReadyAsync(_context, "v1", CancellationToken.None);

        await TickAsync();

        var parts = _context.Frames("v1");
        Assert.Equal([0u, 1u, 2u], parts.Select(p => p.Part));
        Assert.All(parts, p => Assert.Equal(3u, p.PartCount));
        Assert.All(parts, p => Assert.Equal(1UL, p.FrameSequence));
        var assembler = new VideoFrameAssembler();
        VideoFrame? whole = null;
        foreach (var part in parts)
        {
            whole = assembler.Add(part);
        }

        Assert.NotNull(whole);
        Assert.Equal(_screen.ImageSize, whole.Data.Length);
        Assert.Equal(_screen.Content, whole.Data[0]);
    }

    [Fact]
    public async Task ImageLargerThanAllParts_IsSkipped()
    {
        _screen.ImageSize = ScreenStreamer.MaxImageSize + 1;
        await _streamer.OnViewerReadyAsync(_context, "v1", CancellationToken.None);

        await TickAsync();

        Assert.Empty(_context.Frames("v1"));
    }

    [Fact]
    public async Task FlowControl_NoAckForLong_CountsTheFramesAsLost_AndGoesOnWithAKeyframe()
    {
        _screen.Streams.Add(VideoCodec.H264); // inter frames: a decoder that missed frames needs a keyframe
        await _streamer.OnViewerReadyAsync(_context, "v1", CancellationToken.None);
        await AcceptAsync("v1", VideoCodec.H264);
        await OpenWindowAsync();
        var before = _context.Frames("v1").Count;
        for (var i = 0; i < 3; i++)
        {
            _screen.Content++;
            await TickAsync();
        }

        Assert.Equal(before + ScreenStreamer.MaxFramesInFlight, _context.Frames("v1").Count);
        for (var i = 0; i < 12; i++)
        {
            _screen.Content++;
            await TickAsync(); // 14 s after the first frame of the window: still waiting
        }

        Assert.Equal(before + ScreenStreamer.MaxFramesInFlight, _context.Frames("v1").Count);

        _screen.Content++;
        await TickAsync(TimeSpan.FromSeconds(3)); // 17 s: the window counts as lost

        var frames = _context.Frames("v1");
        Assert.Equal(before + ScreenStreamer.MaxFramesInFlight + 1, frames.Count);
        Assert.All(frames, f => Assert.Equal(VideoCodec.H264, f.Codec));
        Assert.Equal([true, false, false, false, false, true], frames.Select(f => f.Keyframe));
    }

    [Fact]
    public async Task FlowControl_StopsAfterThreeUnacknowledged_AndResumesAfterAck()
    {
        await _streamer.OnViewerReadyAsync(_context, "v1", CancellationToken.None);
        await OpenWindowAsync();
        var before = _context.Frames("v1").Count;
        var step = TimeSpan.FromMilliseconds(100);

        for (var i = 0; i < 4; i++)
        {
            _screen.Content++;
            await TickAsync(step);
        }

        Assert.Equal(before + ScreenStreamer.MaxFramesInFlight, _context.Frames("v1").Count);

        await _streamer.HandleAsync(_context, "v1", new SessionPayload { FrameAck = new FrameAck { FrameSequence = (ulong)before + 2 } }, CancellationToken.None);
        for (var i = 0; i < 4; i++)
        {
            _screen.Content++;
            await TickAsync(step);
        }

        Assert.Equal(before + ScreenStreamer.MaxFramesInFlight + 2, _context.Frames("v1").Count);
    }

    [Fact]
    public async Task FlowControl_UnknownLink_OneFrameUntilTheFirstAcknowledgment()
    {
        await _streamer.OnViewerReadyAsync(_context, "v1", CancellationToken.None);

        for (var i = 0; i < 3; i++)
        {
            _screen.Content++;
            await TickAsync();
        }

        Assert.Single(_context.Frames("v1"));
    }

    [Fact]
    public async Task UnchangedImage_IsNotResent_UntilRefreshInterval()
    {
        await _streamer.OnViewerReadyAsync(_context, "v1", CancellationToken.None);
        await TickAsync();
        await Ack("v1");

        await TickAsync(TimeSpan.FromMilliseconds(500));
        await TickAsync(TimeSpan.FromMilliseconds(500));
        Assert.Single(_context.Frames("v1"));

        await TickAsync(ScreenStreamer.RefreshInterval);
        Assert.Equal(2, _context.Frames("v1").Count);
    }

    [Fact]
    public async Task MonitorUnplugged_ViewerMovesToThePrimary_AndGetsTheNewList()
    {
        await _streamer.OnViewerReadyAsync(_context, "v1", CancellationToken.None);
        await _streamer.HandleAsync(_context, "v1", new SessionPayload { SelectMonitor = new SelectMonitor { MonitorId = 2 } }, CancellationToken.None);
        await TickAsync();
        Assert.Equal(2u, _context.Frames("v1")[^1].MonitorId);
        await Ack("v1");

        _screen.Monitors.RemoveAll(m => m.Id == 2); // the right-hand monitor was unplugged
        await TickAsync(ScreenStreamer.MonitorCheckInterval);

        var lists = _context.Sent.Where(s => s.Payload.BodyCase == SessionPayload.BodyOneofCase.MonitorList).ToList();
        Assert.Equal(2, lists.Count); // on joining, and after the change
        Assert.Single(lists[^1].Payload.MonitorList.Monitors);
        Assert.Equal(1u, _context.Frames("v1")[^1].MonitorId); // not a frozen picture of a missing monitor
    }

    [Fact]
    public async Task ScreenGoneForAWhile_ViewerKeepsItsMonitor()
    {
        // A UAC prompt or the lock screen: afterwards the supporter was looking at the primary monitor.
        await _streamer.OnViewerReadyAsync(_context, "v1", CancellationToken.None);
        await _streamer.HandleAsync(_context, "v1", new SessionPayload { SelectMonitor = new SelectMonitor { MonitorId = 2 } }, CancellationToken.None);
        var all = _screen.Monitors.ToList();

        _screen.Monitors.Clear();
        await TickAsync(ScreenStreamer.MonitorCheckInterval);
        _screen.Monitors.AddRange(all);
        _screen.Content++;
        await TickAsync(ScreenStreamer.MonitorCheckInterval);

        var lists = _context.Sent.Where(s => s.Payload.BodyCase == SessionPayload.BodyOneofCase.MonitorList).Select(s => s.Payload.MonitorList.Monitors.Count);
        Assert.Equal([2, 0, 2], lists);
        Assert.Equal(2u, _context.Frames("v1")[^1].MonitorId);
    }

    [Fact]
    public async Task ViewerJoinsBeforeThereIsAScreen_GetsH264_OnceTheSourceCanDoIt()
    {
        // The helper still starts or the desktop is not shared yet: the source has neither monitors nor codecs.
        var all = _screen.Monitors.ToList();
        _screen.Monitors.Clear();
        await _streamer.OnViewerReadyAsync(_context, "v1", CancellationToken.None);
        await AcceptAsync("v1", VideoCodec.H264, VideoCodec.Jpeg);
        await TickAsync(TimeSpan.FromSeconds(1));

        _screen.Monitors.AddRange(all);
        _screen.Streams.Add(VideoCodec.H264);
        await TickAsync(ScreenStreamer.MonitorCheckInterval);
        await TickAsync(TimeSpan.FromSeconds(1));

        var frame = _context.Frames("v1")[^1];
        Assert.Equal((VideoCodec.H264, 1u), (frame.Codec, frame.MonitorId));
    }

    [Fact]
    public async Task UnchangedMonitors_SendNoNewList()
    {
        await _streamer.OnViewerReadyAsync(_context, "v1", CancellationToken.None);

        for (var i = 0; i < 5; i++)
        {
            _screen.Content++;
            await TickAsync(ScreenStreamer.MonitorCheckInterval);
        }

        Assert.Single(_context.Sent, s => s.Payload.BodyCase == SessionPayload.BodyOneofCase.MonitorList);
    }

    [Fact]
    public async Task SelectMonitor_SwitchesMonitor_UnknownIsIgnored()
    {
        await _streamer.OnViewerReadyAsync(_context, "v1", CancellationToken.None);
        await _streamer.HandleAsync(_context, "v1", new SessionPayload { SelectMonitor = new SelectMonitor { MonitorId = 99 } }, CancellationToken.None);
        await TickAsync();
        await Ack("v1");

        await _streamer.HandleAsync(_context, "v1", new SessionPayload { SelectMonitor = new SelectMonitor { MonitorId = 2 } }, CancellationToken.None);
        await TickAsync();

        Assert.Equal([1u, 2u], _context.Frames("v1").Select(f => f.MonitorId));
        Assert.Equal(1280u, _context.Frames("v1")[1].Width);
    }

    [Fact]
    public async Task QualitySettings_LimitFrameRate()
    {
        await _streamer.OnViewerReadyAsync(_context, "v1", CancellationToken.None);
        await _streamer.HandleAsync(_context, "v1", new SessionPayload { QualitySettings = new QualitySettings { MaxFps = 2 } }, CancellationToken.None);

        await TickAsync();
        await Ack("v1");
        _screen.Content++;
        await TickAsync(TimeSpan.FromMilliseconds(100)); // too early for 2 fps
        Assert.Single(_context.Frames("v1"));

        await TickAsync(TimeSpan.FromMilliseconds(500));
        Assert.Equal(2, _context.Frames("v1").Count);
    }

    [Fact]
    public async Task ViewerGone_StopsStreamingToIt()
    {
        await _streamer.OnViewerReadyAsync(_context, "v1", CancellationToken.None);
        await _streamer.OnViewerReadyAsync(_context, "v2", CancellationToken.None);
        _streamer.OnViewerGone("v1");

        await TickAsync();

        Assert.Empty(_context.Frames("v1"));
        Assert.Single(_context.Frames("v2"));
    }

    [Fact]
    public async Task TwoViewersOnSameMonitor_ShareOneCapture()
    {
        await _streamer.OnViewerReadyAsync(_context, "v1", CancellationToken.None);
        await _streamer.OnViewerReadyAsync(_context, "v2", CancellationToken.None);

        await TickAsync();

        Assert.Equal(1, _screen.Captures);
    }

    [Fact]
    public async Task CaptureUnavailable_SendsNothing()
    {
        _screen.Unavailable = true;
        await _streamer.OnViewerReadyAsync(_context, "v1", CancellationToken.None);

        await TickAsync();

        Assert.Empty(_context.Frames("v1"));
    }

    [Fact]
    public async Task H264Viewer_GetsItsOwnStream_StartingWithAKeyframe()
    {
        _screen.Streams.Add(VideoCodec.H264);
        await _streamer.OnViewerReadyAsync(_context, "v1", CancellationToken.None);
        await _streamer.OnViewerReadyAsync(_context, "v2", CancellationToken.None);
        await AcceptAsync("v1", VideoCodec.H264, VideoCodec.Jpeg);

        await TickAsync();
        await Ack("v1");
        await TickAsync(); // unchanged content: a stream still sends (the encoder decides how small)
        await _streamer.HandleAsync(_context, "v1", new SessionPayload { SelectMonitor = new SelectMonitor { MonitorId = 2 } }, CancellationToken.None);
        await Ack("v1");
        await TickAsync();

        var h264 = _context.Frames("v1");
        Assert.All(h264, f => Assert.Equal(VideoCodec.H264, f.Codec));
        Assert.Equal([true, false, true], h264.Select(f => f.Keyframe)); // keyframe again after the monitor change
        Assert.Equal(2u, h264[^1].MonitorId);
        Assert.All(_context.Frames("v2"), f => Assert.Equal(VideoCodec.Jpeg, f.Codec)); // the other viewer stays on JPEG
        Assert.All(_screen.StreamCaptures, c => Assert.Equal("v1", c.Key));
    }

    [Fact]
    public async Task H264Viewer_ImageTheEncoderCannotDo_GetsJpeg_WithoutRepeats_ThenTheStreamAgain()
    {
        _screen.Streams.Add(VideoCodec.H264);
        _screen.StreamAsJpeg = true; // e.g. a 5120×1440 monitor: wider than the encoder supports
        await _streamer.OnViewerReadyAsync(_context, "v1", CancellationToken.None);
        await AcceptAsync("v1", VideoCodec.H264, VideoCodec.Jpeg);

        await TickAsync();
        await Ack("v1");
        await TickAsync(); // unchanged image: not sent again, as for a JPEG viewer
        Assert.Equal(VideoCodec.Jpeg, Assert.Single(_context.Frames("v1")).Codec);

        _screen.Content++;
        await TickAsync();
        Assert.Equal(2, _context.Frames("v1").Count);

        _screen.StreamAsJpeg = false; // e.g. a smaller monitor selected
        await Ack("v1");
        _screen.Content++;
        await TickAsync();
        var resumed = _context.Frames("v1")[^1];
        Assert.Equal((VideoCodec.H264, true), (resumed.Codec, resumed.Keyframe)); // the decoder starts afresh
    }

    [Fact]
    public async Task H264_NotOfferedBySource_FallsBackToJpeg_AndStreamsAreReleased()
    {
        await _streamer.OnViewerReadyAsync(_context, "v1", CancellationToken.None);
        await AcceptAsync("v1", VideoCodec.H264);
        await TickAsync();
        Assert.Equal(VideoCodec.Jpeg, Assert.Single(_context.Frames("v1")).Codec);

        _screen.Streams.Add(VideoCodec.H264);
        await AcceptAsync("v1", VideoCodec.H264);
        _streamer.OnViewerGone("v1");

        Assert.Equal(["v1"], _screen.Released);
        Assert.Equal(VideoCodec.Jpeg, _streamer.ChooseCodec([]));
        Assert.Equal(VideoCodec.Jpeg, _streamer.ChooseCodec([VideoCodec.Jpeg, VideoCodec.H264])); // the viewer's order counts
    }

    [Fact]
    public async Task H264_CaptureFails_KeyframeIsStillOwed()
    {
        _screen.Streams.Add(VideoCodec.H264);
        await _streamer.OnViewerReadyAsync(_context, "v1", CancellationToken.None);
        await AcceptAsync("v1", VideoCodec.H264);
        _screen.Unavailable = true;
        await TickAsync();
        _screen.Unavailable = false;
        await TickAsync();

        Assert.True(Assert.Single(_context.Frames("v1")).Keyframe);
        Assert.Equal([true, true], _screen.StreamCaptures.Select(c => c.Keyframe));
    }

    [Fact]
    public async Task H264Viewer_SwitchesToJpeg_StreamIsReleased()
    {
        _screen.Streams.Add(VideoCodec.H264);
        await _streamer.OnViewerReadyAsync(_context, "v1", CancellationToken.None);
        await AcceptAsync("v1", VideoCodec.H264);
        await TickAsync();
        await Ack("v1");

        await AcceptAsync("v1", VideoCodec.Jpeg);
        await AcceptAsync("v1", VideoCodec.Jpeg); // no stream left: nothing to release again
        await TickAsync();

        Assert.Equal(["v1"], _screen.Released);
        Assert.Equal([VideoCodec.H264, VideoCodec.Jpeg], _context.Frames("v1").Select(f => f.Codec));
    }

    private Task AcceptAsync(string viewerId, params VideoCodec[] codecs)
    {
        var settings = new QualitySettings();
        settings.Codecs.AddRange(codecs);
        return _streamer.HandleAsync(_context, viewerId, new SessionPayload { QualitySettings = settings }, CancellationToken.None);
    }

    /// <summary>Prompt acknowledgments: the link is fast, and the whole window may be used.</summary>
    private async Task OpenWindowAsync()
    {
        for (var i = 1; i < ScreenStreamer.MaxFramesInFlight; i++)
        {
            _screen.Content++;
            await TickAsync();
            await Ack("v1");
        }
    }

    private async Task TickAsync(TimeSpan? advance = null)
    {
        _time.Advance(advance ?? TimeSpan.FromSeconds(1));
        await _streamer.TickAsync(_context, CancellationToken.None);
    }

    private Task Ack(string viewerId)
    {
        var last = _context.Frames(viewerId)[^1].FrameSequence;
        return _streamer.HandleAsync(_context, viewerId, new SessionPayload { FrameAck = new FrameAck { FrameSequence = last } }, CancellationToken.None);
    }
}
