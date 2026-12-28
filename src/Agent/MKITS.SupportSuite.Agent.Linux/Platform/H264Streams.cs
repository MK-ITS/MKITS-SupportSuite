// SPDX-License-Identifier: AGPL-3.0-only
// Copyright (C) MK-ITSolutions and contributors

using MKITS.SupportSuite.Agent.Core.Features;
using MKITS.SupportSuite.Common.Protocol.V0;

namespace MKITS.SupportSuite.Agent.Linux.Platform;

/// <summary>
/// The H.264 encoders of one screen source, one per stream key (viewer) as in ADR-0027. Shared by the X11 and the
/// Wayland source; a new encoder (and with it a keyframe) is started on request and when size, pixel format or
/// quality change; a failing encoder is dropped, and the next frame starts a fresh one. A size for which a fresh encoder
/// failed <see cref="MaxEncoderRefusals"/> times in a row (e.g. openh264 and a monitor beyond its limits) gets JPEG –
/// before, that viewer stayed black.
/// </summary>
internal sealed class H264Streams : IDisposable
{
    private readonly Func<int, int, bool, int, GStreamerH264Encoder> _create;
    private readonly Dictionary<string, (GStreamerH264Encoder Encoder, int Quality)> _encoders = new(StringComparer.Ordinal);
    private readonly Dictionary<(int Width, int Height), int> _refusals = [];
    private readonly Lock _gate = new();
    private bool _disposed;

    public H264Streams()
        : this(GStreamerH264Encoder.Create)
    {
    }

    /// <param name="create">Creates an encoder (width, height, BGRX, bitrate) – replaceable for tests.</param>
    internal H264Streams(Func<int, int, bool, int, GStreamerH264Encoder> create) => _create = create;

    /// <summary>Failures of a fresh encoder in a row after which an image size counts as one it cannot do.</summary>
    internal const int MaxEncoderRefusals = 3;

    /// <summary>The stream codecs Linux sources offer: H.264 when GStreamer has a working encoder.</summary>
    public static IReadOnlyCollection<VideoCodec> Codecs => GStreamerH264Encoder.IsAvailable ? [VideoCodec.H264] : [];

    /// <summary>
    /// Encodes a captured frame for <paramref name="streamKey"/>; <c>null</c> if that was not possible. For a size the
    /// encoder cannot do, <paramref name="jpeg"/> encodes the same frame as JPEG instead (viewers draw it on a stream).
    /// </summary>
    public EncodedFrame? Encode(string streamKey, nint pixels, int width, int height, int stride, bool bgrx, int quality, bool keyframe, Func<EncodedFrame?>? jpeg = null)
    {
        // H.264 (4:2:0) needs even sizes; an odd last column/row is left out (rows keep their stride).
        var evenWidth = width & ~1;
        var evenHeight = height & ~1;
        if (evenWidth == 0 || evenHeight == 0 || pixels == 0)
        {
            return null;
        }

        lock (_gate)
        {
            ObjectDisposedException.ThrowIf(_disposed, this);
            var size = (evenWidth, evenHeight);
            if (jpeg is not null && _refusals.GetValueOrDefault(size) >= MaxEncoderRefusals)
            {
                Release(streamKey);
                return jpeg();
            }

            var fresh = false;
            try
            {
                if (keyframe || !_encoders.TryGetValue(streamKey, out var current) || current.Encoder.Width != evenWidth
                    || current.Encoder.Height != evenHeight || current.Encoder.Bgrx != bgrx || current.Quality != quality)
                {
                    Release(streamKey);
                    fresh = true;
                    current = (_create(evenWidth, evenHeight, bgrx, Bitrate(evenWidth, evenHeight, quality)), quality);
                    _encoders[streamKey] = current;
                }

                var unit = current.Encoder.Encode(pixels, stride, out var isKeyframe);
                if (fresh)
                {
                    _refusals.Remove(size); // this size works
                }

                return new EncodedFrame(VideoCodec.H264, evenWidth, evenHeight, unit, isKeyframe);
            }
            catch (InvalidOperationException)
            {
                // Encoder failed or stalled: drop it; the streamer asks for a keyframe on the next tick. A fresh one that
                // fails at once counts against the size.
                Release(streamKey);
                if (fresh)
                {
                    _refusals[size] = _refusals.GetValueOrDefault(size) + 1;
                }

                return null;
            }
        }
    }

    public void Release(string streamKey)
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
            _disposed = true;
            foreach (var (encoder, _) in _encoders.Values)
            {
                encoder.Dispose();
            }

            _encoders.Clear();
        }
    }

    /// <summary>Same budget as the Windows agent: about 2 (4 for high quality) bits per pixel and second.</summary>
    internal static int Bitrate(int width, int height, int quality) =>
        (int)Math.Clamp((long)width * height * (quality >= 80 ? 4 : 2), 500_000, 40_000_000);
}
