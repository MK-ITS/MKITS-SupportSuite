// SPDX-License-Identifier: AGPL-3.0-only
// Copyright (C) MK-ITSolutions and contributors

using MKITS.SupportSuite.Agent.Core.Features;
using MKITS.SupportSuite.Agent.Windows.Platform;
using MKITS.SupportSuite.Agent.Windows.Platform.Capture;
using MKITS.SupportSuite.Common.Protocol.V0;

namespace MKITS.SupportSuite.Agent.Windows.Tests;

public sealed class ScreenCaptureTests
{
    private static readonly DesktopDisplay Monitor1 = new(new MonitorDescriptor(1, "1", 0, 0, 64, 48, true), @"\\.\DISPLAY1");

    [Fact]
    public void Capture_FirstGrabberFails_NextOneDeliversTheImage()
    {
        var dxgi = new FakeGrabber(succeed: false);
        var gdi = new FakeGrabber(succeed: true);
        using var source = new DesktopScreenSource([dxgi, gdi], () => [Monitor1]);

        var frame = source.Capture(1, 60, CancellationToken.None);

        Assert.NotNull(frame);
        Assert.Equal(VideoCodec.Jpeg, frame.Codec);
        Assert.Equal((64, 48), (frame.Width, frame.Height));
        Assert.Equal([0xFF, 0xD8], frame.Data.Take(2)); // JPEG start of image
        Assert.Equal(1, dxgi.Calls);
        Assert.Equal(1, gdi.Calls);
    }

    [Fact]
    public void CaptureStream_SizeTheEncoderRefuses_GetsJpegAfterAFewTries()
    {
        var created = 0;
        using var source = new DesktopScreenSource([new FakeGrabber(succeed: true)], () => [Monitor1], (_, _, _) =>
        {
            created++;
            throw new InvalidOperationException("media type refused"); // e.g. wider than 4096 (COMException in reality)
        });

        // Refused a few times in a row: nothing yet (the streamer asks again with a keyframe).
        for (var i = 0; i < DesktopScreenSource.MaxEncoderRefusals; i++)
        {
            Assert.Null(source.CaptureStream(1, "v1", VideoCodec.H264, 60, keyframe: true, CancellationToken.None));
        }

        // Then this size gets JPEG – without trying the encoder again.
        var frame = source.CaptureStream(1, "v1", VideoCodec.H264, 60, keyframe: true, CancellationToken.None);
        Assert.NotNull(frame);
        Assert.Equal(VideoCodec.Jpeg, frame.Codec);
        Assert.Equal([0xFF, 0xD8], frame.Data.Take(2));
        Assert.Equal(DesktopScreenSource.MaxEncoderRefusals, created);
    }

    [Fact]
    public void Capture_NoGrabberOrUnknownMonitor_ReturnsNull()
    {
        var grabber = new FakeGrabber(succeed: false);
        using var source = new DesktopScreenSource([grabber], () => [Monitor1]);

        Assert.Null(source.Capture(1, 60, CancellationToken.None));
        Assert.Null(source.Capture(7, 60, CancellationToken.None));
        Assert.Equal(1, grabber.Calls); // the unknown monitor never reaches a grabber
    }

    [Fact]
    public void GetMonitors_WhileNothingCanBeCaptured_IsEmpty_AndComesBack()
    {
        // A UAC prompt or the lock screen, seen from a program without administrator rights.
        var time = new ManualTime();
        var grabber = new FakeGrabber(succeed: true);
        using var source = new DesktopScreenSource([grabber], () => [Monitor1], timeProvider: time);
        Assert.NotNull(source.Capture(1, 60, CancellationToken.None));

        grabber.Succeed = false;
        Assert.Null(source.Capture(1, 60, CancellationToken.None));
        Assert.Single(source.GetMonitors()); // a desktop switch takes a moment
        time.Advance(DesktopScreenSource.FailingAfter);
        Assert.Null(source.Capture(1, 60, CancellationToken.None));
        Assert.Empty(source.GetMonitors());

        grabber.Succeed = true; // nobody captures while there is no monitor: it is tried here
        time.Advance(DesktopScreenSource.ProbeInterval);
        Assert.Single(source.GetMonitors());
        Assert.NotNull(source.Capture(1, 60, CancellationToken.None));
    }

    [Fact]
    public void GetMonitors_OneMonitorCannotBeCaptured_ListsTheOther()
    {
        var time = new ManualTime();
        var second = new DesktopDisplay(new MonitorDescriptor(2, "2", 64, 0, 64, 48, false), @"\\.\DISPLAY2");
        var grabber = new FakeGrabber(succeed: true) { Broken = second.DeviceName };
        using var source = new DesktopScreenSource([grabber], () => [Monitor1, second], timeProvider: time);

        Assert.Null(source.Capture(2, 60, CancellationToken.None));
        time.Advance(DesktopScreenSource.FailingAfter);

        Assert.Equal(1u, Assert.Single(source.GetMonitors()).Id);
    }

    [Fact]
    public void UnplugMonitor_ReleasesItsImage()
    {
        var second = new DesktopDisplay(new MonitorDescriptor(2, "2", 64, 0, 64, 48, false), @"\\.\DISPLAY2");
        DesktopDisplay[] displays = [Monitor1, second];
        var grabber = new FakeGrabber(succeed: true);
        using var source = new DesktopScreenSource([grabber], () => displays);
        Assert.NotNull(source.Capture(2, 60, CancellationToken.None));
        var before = grabber.LastFrame;

        displays = [Monitor1]; // the streamer goes on with the other monitor and never asks for this one again
        Assert.NotNull(source.Capture(1, 60, CancellationToken.None));
        displays = [Monitor1, second];
        Assert.NotNull(source.Capture(2, 60, CancellationToken.None));

        Assert.NotNull(before);
        Assert.NotSame(before, grabber.LastFrame);
    }

    [Fact]
    public void AttachedMonitors_MatchWindowsForms()
    {
        var expected = Screen.AllScreens.Select(s => (s.DeviceName, s.Bounds, s.Primary));

        var actual = AttachedMonitors.Current()
            .Select(d => (d.DeviceName, new Rectangle(d.Monitor.Left, d.Monitor.Top, d.Monitor.Width, d.Monitor.Height), d.Monitor.Primary));

        Assert.Equal(expected, actual);
    }

    [Fact]
    public void Capture_MonitorResized_FrameIsReallocatedAndStartsEmpty()
    {
        var grabber = new FakeGrabber(succeed: true);
        var display = Monitor1;
        using var source = new DesktopScreenSource([grabber], () => [display]);

        source.Capture(1, 60, CancellationToken.None);
        source.Capture(1, 60, CancellationToken.None);
        display = Monitor1 with { Monitor = Monitor1.Monitor with { Width = 32, Height = 24 } };
        var resized = source.Capture(1, 60, CancellationToken.None);

        Assert.Equal([false, true, false], grabber.HadContent);
        Assert.Equal((32, 24), (resized!.Width, resized.Height));
    }

    [Fact]
    public void Dispose_DisposesGrabbers_LaterCapturesReturnNull()
    {
        var grabber = new FakeGrabber(succeed: true);
        var source = new DesktopScreenSource([grabber], () => [Monitor1]);

        source.Dispose();
        source.Dispose();

        Assert.True(grabber.Disposed);
        Assert.Null(source.Capture(1, 60, CancellationToken.None));
    }

    [Fact]
    public void FrameBuffer_BitmapIsAViewOfThePixels()
    {
        using var frame = new FrameBuffer();
        frame.EnsureSize(4, 2);
        frame.Pixels[(1 * frame.Stride) + 4] = 0x11; // pixel (1, 1): blue
        frame.Pixels[(1 * frame.Stride) + 5] = 0x22; // green
        frame.Pixels[(1 * frame.Stride) + 6] = 0x33; // red

        Assert.Equal(System.Drawing.Color.FromArgb(0x33, 0x22, 0x11).ToArgb(), frame.Bitmap.GetPixel(1, 1).ToArgb());
    }

    [Fact]
    public void DxgiGrabber_UnknownOutput_IsLeftToGdi()
    {
        var time = new ManualTime();
        using var dxgi = new DxgiGrabber(time);
        using var frame = new FrameBuffer();
        frame.EnsureSize(64, 48);
        var nowhere = Monitor1 with { DeviceName = @"\\.\NO-SUCH-DISPLAY" };

        // Enumerates the real adapters and outputs (exercises the DXGI calls) without finding the name.
        Assert.False(dxgi.Grab(nowhere, frame));
        time.Advance(DxgiGrabber.RetryAfter / 2);
        Assert.False(dxgi.Grab(nowhere, frame));
        time.Advance(DxgiGrabber.RetryAfter);
        Assert.False(dxgi.Grab(nowhere, frame));
        Assert.False(frame.HasContent);
    }

    [Fact]
    public void RealScreen_EveryMonitorCanBeCaptured_WithDxgiOrGdi()
    {
        using var source = new DesktopScreenSource();
        foreach (var monitor in source.GetMonitors())
        {
            // Twice: DXGI's second frame usually times out (unchanged screen) and must reuse the first image.
            var first = source.Capture(monitor.Id, 60, CancellationToken.None);
            var second = source.Capture(monitor.Id, 60, CancellationToken.None);
            if (first is null)
            {
                continue; // no interactive desktop on this machine (service session): nothing can capture
            }

            Assert.Equal((monitor.Width, monitor.Height), (first.Width, first.Height));
            Assert.NotNull(second);
        }
    }

    private sealed class FakeGrabber(bool succeed) : IDesktopGrabber
    {
        public bool Succeed { get; set; } = succeed;

        public FrameBuffer? LastFrame { get; private set; }

        /// <summary>A device that never delivers.</summary>
        public string? Broken { get; init; }

        public int Calls { get; private set; }

        public List<bool> HadContent { get; } = [];

        public bool Disposed { get; private set; }

        public bool Grab(DesktopDisplay display, FrameBuffer frame)
        {
            Calls++;
            HadContent.Add(frame.HasContent);
            if (!Succeed || display.DeviceName == Broken)
            {
                return false;
            }

            LastFrame = frame;
            frame.Pixels.Fill(0x80);
            frame.HasContent = true;
            return true;
        }

        public void Dispose() => Disposed = true;
    }

    private sealed class ManualTime : TimeProvider
    {
        private DateTimeOffset _now = new(2026, 11, 2, 12, 0, 0, TimeSpan.Zero);

        public override DateTimeOffset GetUtcNow() => _now;

        public override long TimestampFrequency => TimeSpan.TicksPerSecond;

        public override long GetTimestamp() => _now.Ticks;

        public void Advance(TimeSpan by) => _now += by;
    }
}
