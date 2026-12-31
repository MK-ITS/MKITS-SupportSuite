// SPDX-License-Identifier: AGPL-3.0-only
// Copyright (C) MK-ITSolutions and contributors

using System.Globalization;
using MKITS.SupportSuite.Agent.Core.Features;
using MKITS.SupportSuite.Agent.Linux.Platform;
using MKITS.SupportSuite.Common.Protocol.V0;

namespace MKITS.SupportSuite.Agent.Linux.Wayland;

/// <summary>
/// The screens the user shared in the portal dialog, one PipeWire stream each. Monitor geometry is the stream's
/// logical position and size (what input coordinates refer to); frames have the stream's pixel size, which differs
/// with display scaling. A screen that is no longer shared is no longer listed and gives no picture.
/// </summary>
/// <param name="streams">The shared screens.</param>
/// <param name="closed">The desktop ended the sharing of all of them.</param>
internal sealed class WaylandScreenSource(IReadOnlyList<(PortalStream Stream, PipeWireCapture Capture)> streams, Func<bool> closed) : IScreenSource, IDisposable
{
    private readonly JpegEncoder _encoder = new();
    private readonly Lock _encoderLock = new();
    private readonly H264Streams _streams = new();

    public IReadOnlyCollection<VideoCodec> StreamCodecs => H264Streams.Codecs;

    /// <summary>No screen is shared any more.</summary>
    public bool Stopped => closed() || streams.All(s => s.Capture.Stopped);

    public IReadOnlyList<MonitorDescriptor> GetMonitors() => closed()
        ? []
        : streams.Select((s, i) => (s.Stream, s.Capture, Index: i))
            .Where(s => !s.Capture.Stopped)
            .Select(s => new MonitorDescriptor(
                (uint)(s.Index + 1), (s.Index + 1).ToString(CultureInfo.InvariantCulture),
                s.Stream.X, s.Stream.Y, s.Stream.Width, s.Stream.Height, Primary: s.Index == 0))
            .ToList();

    public EncodedFrame? Capture(uint monitorId, int quality, CancellationToken cancellationToken)
    {
        if (monitorId < 1 || monitorId > streams.Count || closed())
        {
            return null;
        }

        var capture = streams[(int)monitorId - 1].Capture;
        lock (_encoderLock)
        {
            return capture.WithLatestFrame<EncodedFrame?>(
                (pixels, width, height, stride, bgrx) => _encoder.Encode(pixels, width, height, stride, bgrx, quality) is { } jpeg
                    ? new EncodedFrame(VideoCodec.Jpeg, width, height, jpeg, Keyframe: true)
                    : null,
                null);
        }
    }

    public EncodedFrame? CaptureStream(uint monitorId, string streamKey, VideoCodec codec, int quality, bool keyframe, CancellationToken cancellationToken)
    {
        if (codec != VideoCodec.H264 || monitorId < 1 || monitorId > streams.Count || closed())
        {
            return null;
        }

        // The JPEG encoder's lock before the frame's, as in Capture: the other order could deadlock with it.
        lock (_encoderLock)
        {
            return streams[(int)monitorId - 1].Capture.WithLatestFrame<EncodedFrame?>(
                (pixels, width, height, stride, bgrx) => _streams.Encode(streamKey, pixels, width, height, stride, bgrx, quality, keyframe, () =>
                    _encoder.Encode(pixels, width, height, stride, bgrx, quality) is { } jpeg
                        ? new EncodedFrame(VideoCodec.Jpeg, width, height, jpeg, Keyframe: true)
                        : null),
                null);
        }
    }

    public void ReleaseStream(string streamKey) => _streams.Release(streamKey);

    public void Dispose()
    {
        _streams.Dispose();
        foreach (var (_, capture) in streams)
        {
            capture.Dispose();
        }

        lock (_encoderLock)
        {
            _encoder.Dispose();
        }
    }
}
