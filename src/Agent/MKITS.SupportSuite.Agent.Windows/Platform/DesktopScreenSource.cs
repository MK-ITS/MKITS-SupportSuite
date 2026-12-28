// SPDX-License-Identifier: AGPL-3.0-only
// Copyright (C) MK-ITSolutions and contributors

using System.Drawing.Imaging;
using System.Globalization;
using MKITS.SupportSuite.Agent.Core.Features;
using MKITS.SupportSuite.Agent.Windows.Platform.Capture;
using MKITS.SupportSuite.Agent.Windows.Platform.MediaFoundation;
using MKITS.SupportSuite.Common.Protocol.V0;

namespace MKITS.SupportSuite.Agent.Windows.Platform;

/// <summary>
/// The screen of the desktop this process runs on: captured with DXGI Desktop Duplication where possible, otherwise
/// with GDI (8.1), and sent as JPEG or as H.264 streams through Media Foundation (one encoder per stream, ADR-0027).
/// One image per monitor is shared by all viewers and codecs. The secure desktop (UAC, lock screen) cannot be captured
/// from a user process – the service helper (Phase 8.4) covers that.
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
    private bool _disposed;

    public DesktopScreenSource()
        : this([new DxgiGrabber(), new GdiGrabber()], Displays)
    {
    }

    /// <param name="grabbers">Capture methods, preferred first.</param>
    /// <param name="displays">The monitors (internal for tests).</param>
    /// <param name="createEncoder">Creates an H.264 encoder (width, height, bitrate; tests pass their own).</param>
    internal DesktopScreenSource(
        IReadOnlyList<IDesktopGrabber> grabbers, Func<IReadOnlyList<DesktopDisplay>> displays, Func<int, int, int, H264Encoder>? createEncoder = null)
    {
        _grabbers = grabbers;
        _displays = displays;
        _createEncoder = createEncoder ?? ((width, height, bitrate) => new H264Encoder(width, height, bitrate));
    }

    /// <summary>Refusals in a row after which an image size counts as one the encoder cannot do.</summary>
    internal const int MaxEncoderRefusals = 3;

    public IReadOnlyCollection<VideoCodec> StreamCodecs => H264Encoder.IsAvailable ? [VideoCodec.H264] : [];

    public IReadOnlyList<MonitorDescriptor> GetMonitors() => _displays().Select(d => d.Monitor).ToList();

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

    /// <summary>The monitors as Windows reports them, numbered from 1 in its order.</summary>
    private static IReadOnlyList<DesktopDisplay> Displays() =>
        Screen.AllScreens
            .Select((screen, index) => new DesktopDisplay(
                new MonitorDescriptor(
                    StableId(screen.DeviceName, index),
                    (index + 1).ToString(CultureInfo.InvariantCulture), // the viewer shows "primary" itself (localized)
                    screen.Bounds.Left,
                    screen.Bounds.Top,
                    screen.Bounds.Width,
                    screen.Bounds.Height,
                    screen.Primary),
                screen.DeviceName))
            .ToList();

    /// <summary>
    /// The monitor's id from its device name (<c>\\.\DISPLAY3</c> → 3): unlike the position in the list it stays the same
    /// when another monitor is unplugged, so a viewer never silently ends up watching a different screen.
    /// </summary>
    internal static uint StableId(string deviceName, int index)
    {
        var end = deviceName.Length;
        var start = end;
        while (start > 0 && char.IsAsciiDigit(deviceName[start - 1]))
        {
            start--;
        }

        return start < end
            && uint.TryParse(deviceName.AsSpan(start, end - start), NumberStyles.None, CultureInfo.InvariantCulture, out var number)
            && number > 0
                ? number
                : (uint)(index + 1);
    }

    /// <summary>The current image of a monitor, from the first grabber that can deliver it (caller holds the lock).</summary>
    private FrameBuffer? Grab(uint monitorId)
    {
        var display = _displays().FirstOrDefault(d => d.Monitor.Id == monitorId);
        if (_disposed || display is null || display.Monitor.Width <= 0 || display.Monitor.Height <= 0)
        {
            return null;
        }

        if (!_frames.TryGetValue(monitorId, out var frame))
        {
            frame = new FrameBuffer();
            _frames[monitorId] = frame;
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
