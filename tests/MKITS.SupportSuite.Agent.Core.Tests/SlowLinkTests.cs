// SPDX-License-Identifier: AGPL-3.0-only
// Copyright (C) MK-ITSolutions and contributors

using MKITS.SupportSuite.Agent.Core.Features;
using MKITS.SupportSuite.Common.Protocol.V0;

namespace MKITS.SupportSuite.Agent.Core.Tests;

/// <summary>The JPEG picture over links of different speed: every byte takes its time and waits behind earlier ones.</summary>
public sealed class SlowLinkTests : IAsyncDisposable
{
    private const int TickMs = 50;
    private const int RoundTripMs = 40;
    private const int FullImage = 300_000;

    private readonly FakeScreenSource _screen = new() { ImageSizeForQuality = quality => quality * FullImage / 60 };
    private readonly RecordingContext _context = new();
    private readonly ManualTime _time = new(DateTimeOffset.UnixEpoch);
    private readonly ScreenStreamer _streamer;
    private readonly Queue<(DateTimeOffset At, ulong Sequence)> _acks = new();
    private readonly List<TimeSpan> _delays = [];
    private DateTimeOffset _linkFreeAt;
    private int _seen;

    public SlowLinkTests() => _streamer = new ScreenStreamer(_screen, _time);

    public ValueTask DisposeAsync() => _streamer.DisposeAsync();

    [Fact]
    public async Task ChangingScreen_OneMegabit_PictureStaysCurrent_WithLowerQuality()
    {
        await _streamer.OnViewerReadyAsync(_context, "v1", CancellationToken.None);
        await RunAsync(seconds: 20, bytesPerSecond: 125_000, changing: true);

        _delays.Clear();
        await RunAsync(seconds: 20, bytesPerSecond: 125_000, changing: true);

        // Three images of 300 KB at a time were 7 seconds behind, one every 2.4 seconds.
        Assert.All(_delays, delay => Assert.InRange(delay.TotalSeconds, 0, 1.2));
        Assert.InRange(_delays.Count, 15, int.MaxValue);
    }

    [Fact]
    public async Task ChangingScreen_FastLink_KeepsFullQualityAndFrameRate()
    {
        await _streamer.OnViewerReadyAsync(_context, "v1", CancellationToken.None);

        await RunAsync(seconds: 20, bytesPerSecond: 12_500_000, changing: true);

        Assert.All(_context.Frames("v1"), frame => Assert.Equal(60, frame.Data[^1]));
        Assert.InRange(_context.Frames("v1").Count, 180, 201); // 10 frames per second
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)] // the viewer wants H.264, but the encoder cannot do this size
    public async Task ScreenBecomesStill_GetsFullQualityOnce_ThenTheLinkIsIdle(bool inPlaceOfStream)
    {
        await _streamer.OnViewerReadyAsync(_context, "v1", CancellationToken.None);
        if (inPlaceOfStream)
        {
            _screen.Streams.Add(VideoCodec.H264);
            _screen.StreamAsJpeg = true;
            await _streamer.HandleAsync(_context, "v1", new SessionPayload { QualitySettings = new QualitySettings { Codecs = { VideoCodec.H264 } } }, CancellationToken.None);
        }

        await RunAsync(seconds: 20, bytesPerSecond: 125_000, changing: true);
        Assert.InRange(_context.Frames("v1")[^1].Data[^1], 1, 59);
        var before = _context.Frames("v1").Count;

        await RunAsync(seconds: 25, bytesPerSecond: 125_000, changing: false);

        var still = _context.Frames("v1").Skip(before).ToList();
        Assert.InRange(still.Count, 1, 2); // perhaps the last change, then the full image
        Assert.Equal(60, still[^1].Data[^1]);
    }

    [Fact]
    public async Task LinkBecomesFaster_QualityReturns()
    {
        await _streamer.OnViewerReadyAsync(_context, "v1", CancellationToken.None);
        await RunAsync(seconds: 20, bytesPerSecond: 125_000, changing: true);

        await RunAsync(seconds: 20, bytesPerSecond: 12_500_000, changing: true);

        Assert.Equal(60, _context.Frames("v1")[^1].Data[^1]);
    }

    [Fact]
    public async Task ViewersWithDifferentLinks_DoNotAffectEachOther()
    {
        await _streamer.OnViewerReadyAsync(_context, "v1", CancellationToken.None);
        await _streamer.OnViewerReadyAsync(_context, "v2", CancellationToken.None);

        var seen = 0;
        for (var i = 0; i < 200; i++)
        {
            foreach (var frame in _context.Frames("v2").Skip(seen).ToList())
            {
                seen++;
                await AckAsync("v2", frame.FrameSequence); // at once
            }

            await StepAsync(125_000, changing: true);
        }

        Assert.InRange(_context.Frames("v1")[^1].Data[^1], 1, 59);
        Assert.All(_context.Frames("v2"), frame => Assert.Equal(60, frame.Data[^1]));
    }

    private async Task RunAsync(int seconds, int bytesPerSecond, bool changing)
    {
        for (var i = 0; i < seconds * 1000 / TickMs; i++)
        {
            await StepAsync(bytesPerSecond, changing);
        }
    }

    private async Task StepAsync(int bytesPerSecond, bool changing)
    {
        _time.Advance(TimeSpan.FromMilliseconds(TickMs));
        var now = _time.GetUtcNow();
        while (_acks.TryPeek(out var ack) && ack.At <= now)
        {
            _acks.Dequeue();
            await AckAsync("v1", ack.Sequence);
        }

        if (changing)
        {
            _screen.Content++;
        }

        await _streamer.TickAsync(_context, CancellationToken.None);
        foreach (var frame in _context.Frames("v1").Skip(_seen).ToList())
        {
            _seen++;
            _linkFreeAt = (_linkFreeAt > now ? _linkFreeAt : now) + TimeSpan.FromSeconds((double)frame.Data.Length / bytesPerSecond);
            _delays.Add(_linkFreeAt - now);
            _acks.Enqueue((_linkFreeAt + TimeSpan.FromMilliseconds(RoundTripMs), frame.FrameSequence));
        }
    }

    private Task AckAsync(string viewerId, ulong sequence) =>
        _streamer.HandleAsync(_context, viewerId, new SessionPayload { FrameAck = new FrameAck { FrameSequence = sequence } }, CancellationToken.None);
}
