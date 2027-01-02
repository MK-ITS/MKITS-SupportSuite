// SPDX-License-Identifier: AGPL-3.0-only
// Copyright (C) MK-ITSolutions and contributors

using System.Drawing.Imaging;
using MKITS.SupportSuite.Agent.Core.Features;
using MKITS.SupportSuite.Agent.Windows.Platform.Capture;
using MKITS.SupportSuite.Agent.Windows.Platform.MediaFoundation;
using MKITS.SupportSuite.Common.Protocol.V0;
using MKITS.SupportSuite.Common.Timing;

namespace MKITS.SupportSuite.Agent.Windows.Platform;

/// <summary>
/// The screen of the desktop this process runs on: captured with DXGI Desktop Duplication where possible, otherwise
/// with GDI (8.1), and sent as JPEG or as H.264 streams through Media Foundation (one encoder per stream, ADR-0027).
/// One image per monitor is shared by all viewers and codecs. The secure desktop (UAC, lock screen) cannot be captured
/// from a user process – the service helper (Phase 8.4) covers that. Without it, no monitor is listed as long as nothing can
/// be captured, so the viewers can say so instead of showing the last picture as if nothing happened on the screen.
/// </summary>
public sealed class DesktopScreenSource : IScreenSource, IDisposable
{
    private static readonly ImageCodecInfo JpegCodec = ImageCodecInfo.GetImageEncoders().First(c => c.FormatID == ImageFormat.Jpeg.Guid);

    private readonly IReadOnlyList<IDesktopGrabber> _grabbers;
    private readonly Func<IReadOnlyList<DesktopDisplay>> _displays;
    private readonly Dictionary<uint, FrameBuffer> _frames = [];
    private readonly Dictionary<string, (H264Encoder Encoder, int Quality)> _encoders = new(StringComparer.Ordinal);
    private readonly Func<int, int, int, H264Encoder> _createEncoder;

    /// <summary>
    /// Image sizes the encoder refused <see cref="MaxEncoderRefusals"/> times in a row (e.g. a 5120×1440 monitor: wider
    /// than Windows' H.264 encoder supports). Streams of these sizes get JPEG – before, they stayed black.
    /// </summary>
    private readonly Dictionary<(int Width, int Height), int> _refusals = [];
    private readonly Lock _gate = new();
    private readonly TimeProvider _time;
    private bool _disposed;

    /// <summary>Since when captures have been failing; <c>null</c> after the last one worked.</summary>
    private DateTimeOffset? _failingSince;
    private DateTimeOffset _nextProbe;
    private HashSet<uint> _capturable = [];
    private volatile IReadOnlyList<MonitorDescriptor>? _lastMonitors;

    public DesktopScreenSource()
        : this([new DxgiGrabber(), new GdiGrabber()], AttachedMonitors.Current)
    {
    }

    /// <param name="grabbers">Capture methods, preferred first.</param>
    /// <param name="displays">The monitors (internal for tests).</param>
    /// <param name="createEncoder">Creates an H.264 encoder (width, height, bitrate; tests pass their own).</param>
    /// <param name="timeProvider">The clock.</param>
    internal DesktopScreenSource(
        IReadOnlyList<IDesktopGrabber> grabbers, Func<IReadOnlyList<DesktopDisplay>> displays, Func<int, int, int, H264Encoder>? createEncoder = null,
        TimeProvider? timeProvider = null)
    {
        _grabbers = grabbers;
        _displays = displays;
        _time = timeProvider ?? TimeProvider.System;
        _createEncoder = createEncoder ?? ((width, height, bitrate) => new H264Encoder(width, height, bitrate));
    }

    /// <summary>Refusals in a row after which an image size counts as one the encoder cannot do.</summary>
    internal const int MaxEncoderRefusals = 3;

    public IReadOnlyCollection<VideoCodec> StreamCodecs => H264Encoder.IsAvailable ? [VideoCodec.H264] : [];

    /// <summary>
    /// How long captures may fail before the monitors count as not available. Switching to another desktop or resolution
    /// takes a moment and is not worth a message.
    /// </summary>
    internal static readonly TimeSpan FailingAfter = TimeSpan.FromSeconds(2);

    /// <summary>How often a screen that is not available is tried again.</summary>
    internal static readonly TimeSpan ProbeInterval = TimeSpan.FromSeconds(1);

    /// <summary>The monitors that can be captured: all of them, unless captures have been failing for a while.</summary>
    public IReadOnlyList<MonitorDescriptor> GetMonitors()
    {
        // Every mouse event asks: it must not wait for a capture or an encoder at work.
        if (!_gate.TryEnter())
        {
            if (_lastMonitors is { } last)
            {
                return last;
            }

            _gate.Enter();
        }

        try
        {
            return _lastMonitors = CapturableMonitors();
        }
        finally
        {
            _gate.Exit();
        }
    }

    /// <summary>Caller holds the lock.</summary>
    private List<MonitorDescriptor> CapturableMonitors()
    {
        var displays = AttachedDisplays();
        var now = _time.GetSteadyTime();
        if (_disposed || _failingSince is not { } since || now - since < FailingAfter)
        {
            return displays.Select(d => d.Monitor).ToList();
        }

        if (now >= _nextProbe)
        {
            _nextProbe = now + ProbeInterval;
            _capturable = displays.Where(d => GrabDisplay(d) is not null).Select(d => d.Monitor.Id).ToHashSet();
            if (_capturable.Count == displays.Count)
            {
                _failingSince = null;
            }
        }

        return displays.Where(d => _capturable.Contains(d.Monitor.Id)).Select(d => d.Monitor).ToList();
    }

    public EncodedFrame? Capture(uint monitorId, int quality, CancellationToken cancellationToken)
    {
        lock (_gate)
        {
            return Grab(monitorId) is { } frame ? Jpeg(frame, quality) : null;
        }
    }

    public EncodedFrame? CaptureStream(uint monitorId, string streamKey, VideoCodec codec, int quality, bool keyframe, CancellationToken cancellationToken)
    {
        if (codec != VideoCodec.H264)
        {
            return null;
        }

        lock (_gate)
        {
            if (Grab(monitorId) is not { } frame)
            {
                return null;
            }

            var width = frame.Width & ~1; // H.264 (NV12) needs even sizes; an odd last column/row is left out
            var height = frame.Height & ~1;
            if (width == 0 || height == 0)
            {
                return null;
            }

            if (_refusals.GetValueOrDefault((width, height)) >= MaxEncoderRefusals)
            {
                ReleaseStream(streamKey);
                return Jpeg(frame, quality); // the viewer draws JPEG frames on an H.264 stream too
            }

            try
            {
                // A new encoder starts with a keyframe: used for keyframe requests and size or quality changes.
                if (keyframe || !_encoders.TryGetValue(streamKey, out var current) || current.Encoder.Width != width
                    || current.Encoder.Height != height || current.Quality != quality)
                {
                    ReleaseStream(streamKey);
                    H264Encoder encoder;
                    try
                    {
                        encoder = _createEncoder(width, height, Bitrate(width, height, quality));
                    }
                    catch (Exception ex) when (ex is System.Runtime.InteropServices.COMException or InvalidOperationException)
                    {
                        // Refused at the start (a size the encoder does not support, or briefly no resources): once
                        // too often in a row for this size, it gets JPEG; until then the streamer asks again.
                        _refusals[(width, height)] = _refusals.GetValueOrDefault((width, height)) + 1;
                        return null;
                    }

                    _refusals.Remove((width, height));
                    current = (encoder, quality);
                    _encoders[streamKey] = current;
                }

                var unit = current.Encoder.Encode(frame.Pixels, frame.Stride, out var isKeyframe);
                return unit is null ? null : new EncodedFrame(VideoCodec.H264, width, height, unit, isKeyframe);
            }
            catch (Exception ex) when (ex is System.Runtime.InteropServices.COMException or InvalidOperationException)
            {
                // Encoder failure (e.g. out of resources): drop it; the streamer asks for a keyframe on the next tick.
                ReleaseStream(streamKey);
                return null;
            }
        }
    }

    private static EncodedFrame Jpeg(FrameBuffer frame, int quality)
    {
        using var stream = new MemoryStream();
        using var parameters = new EncoderParameters(1);
        parameters.Param[0] = new EncoderParameter(Encoder.Quality, (long)Math.Clamp(quality, 1, 100));
        frame.Bitmap.Save(stream, JpegCodec, parameters);
        return new EncodedFrame(VideoCodec.Jpeg, frame.Width, frame.Height, stream.ToArray(), Keyframe: true);
    }

    public void ReleaseStream(string streamKey)
    {
        lock (_gate)
        {
            if (_encoders.Remove(streamKey, out var stream))
            {
                stream.Encoder.Dispose();
            }
        }
    }

    public void Dispose()
    {
        lock (_gate)
        {
            if (_disposed)
            {
                return;
            }

            _disposed = true;
            foreach (var frame in _frames.Values)
            {
                frame.Dispose();
            }

            _frames.Clear();
            foreach (var (encoder, _) in _encoders.Values)
            {
                encoder.Dispose();
            }

            _encoders.Clear();
            foreach (var grabber in _grabbers)
            {
                grabber.Dispose();
            }
        }
    }

    /// <summary>
    /// Bits per second: screen content compresses well; about 2 bits per pixel and second at normal quality
    /// (1080p ≈ 4 Mbit/s), twice that when the viewer prefers quality.
    /// </summary>
    internal static int Bitrate(int width, int height, int quality) =>
        (int)Math.Clamp((long)width * height * (quality >= 80 ? 4 : 2), 500_000, 40_000_000);

    /// <summary>The current image of a monitor, from the first grabber that can deliver it (caller holds the lock).</summary>
    private FrameBuffer? Grab(uint monitorId)
    {
        if (_disposed)
        {
            return null;
        }

        if (AttachedDisplays().FirstOrDefault(d => d.Monitor.Id == monitorId) is not { } display)
        {
            return null;
        }

        var frame = GrabDisplay(display);
        if (frame is not null)
        {
            _failingSince = null;
        }
        else if (_failingSince is null)
        {
            _failingSince = _time.GetSteadyTime();
            _nextProbe = default;
        }

        return frame;
    }

    /// <summary>The monitors right now; releases the images of unplugged ones, tens of megabytes each (caller holds the lock).</summary>
    private IReadOnlyList<DesktopDisplay> AttachedDisplays()
    {
        var displays = _displays();
        foreach (var id in _frames.Keys.Where(id => displays.All(d => d.Monitor.Id != id)).ToList())
        {
            _frames.Remove(id, out var unplugged);
            unplugged?.Dispose();
        }

        return displays;
    }

    private FrameBuffer? GrabDisplay(DesktopDisplay display)
    {
        if (display.Monitor.Width <= 0 || display.Monitor.Height <= 0)
        {
            return null;
        }

        if (!_frames.TryGetValue(display.Monitor.Id, out var frame))
        {
            frame = new FrameBuffer();
            _frames[display.Monitor.Id] = frame;
        }

        frame.EnsureSize(display.Monitor.Width, display.Monitor.Height);
        foreach (var grabber in _grabbers)
        {
            if (grabber.Grab(display, frame))
            {
                return frame;
            }
        }

        return null;
    }
}
