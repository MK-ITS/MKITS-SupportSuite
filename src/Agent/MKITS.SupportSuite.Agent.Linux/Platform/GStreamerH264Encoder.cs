// SPDX-License-Identifier: AGPL-3.0-only
// Copyright (C) MK-ITSolutions and contributors

using System.Globalization;
using MKITS.SupportSuite.Agent.Core.Video;
using MKITS.SupportSuite.Agent.Linux.Native;

namespace MKITS.SupportSuite.Agent.Linux.Platform;

/// <summary>
/// H.264 (Annex B, one access unit per frame, no B-frames) through the system's GStreamer (ADR-0030): appsrc →
/// videoconvert → an H.264 encoder element → appsink. The agent ships no encoder; it uses the first element of
/// <see cref="Candidates"/> that works on this computer, and JPEG when none does. A keyframe is forced by starting a
/// new encoder (as on Windows), so every instance begins with one.
/// </summary>
internal sealed class GStreamerH264Encoder : IDisposable
{
    /// <summary>Encoder elements, preferred first, with their settings for low latency: <c>{0}</c> = bitrate in bit/s, <c>{1}</c> in kbit/s.</summary>
    internal static readonly IReadOnlyList<(string Element, string Settings)> Candidates =
    [
        // gstreamer1.0-plugins-ugly; bitrate in kbit/s.
        ("x264enc", "x264enc tune=zerolatency speed-preset=ultrafast bframes=0 key-int-max=300 threads=2 byte-stream=true bitrate={1}"),
        // gstreamer1.0-plugins-bad (with Cisco's or the distribution's OpenH264).
        ("openh264enc", "openh264enc usage-type=screen complexity=low gop-size=300 bitrate={0}"),
    ];

    /// <summary>
    /// How long a frame may take: pipeline start, plugin loading, or a computer that is busy with something else. An
    /// encoder that is given up starts again with a whole picture, which takes even longer.
    /// </summary>
    private static readonly TimeSpan FrameTimeout = TimeSpan.FromSeconds(5);

    /// <summary>After this, encoders that are installed but did not work are tried again: perhaps they were only slow.</summary>
    private static readonly TimeSpan RetryInterval = TimeSpan.FromMinutes(5);

    private static readonly Lock SelectGate = new();
    private static string? _selected;
    private static long? _selectedAt; // Environment.TickCount64

    private readonly string _settings;
    private nint _pipeline;
    private nint _source;
    private nint _sink;

    /// <summary>Starts a pipeline: <c>settings</c> from <see cref="Candidates"/>, even sizes, bitrate in bit/s.</summary>
    internal GStreamerH264Encoder(string settings, int width, int height, bool bgrx, int bitrate)
    {
        if (width <= 0 || height <= 0 || width % 2 != 0 || height % 2 != 0)
        {
            throw new ArgumentOutOfRangeException(nameof(width), "H.264 (4:2:0) needs positive, even sizes.");
        }

        _settings = settings;
        Width = width;
        Height = height;
        Bgrx = bgrx;
        Bitrate = bitrate;
        try
        {
            Start(Describe(settings, width, height, bgrx, bitrate));
        }
        catch
        {
            Dispose();
            throw;
        }
    }

    /// <summary>Whether GStreamer and a working H.264 encoder are installed (checked by encoding a test frame, until one works).</summary>
    public static bool IsAvailable => Selected() is not null;

    public int Width { get; }

    public int Height { get; }

    public bool Bgrx { get; }

    public int Bitrate { get; }

    /// <summary>A new encoder with the selected element; throws if none <see cref="IsAvailable"/>.</summary>
    public static GStreamerH264Encoder Create(int width, int height, bool bgrx, int bitrate) =>
        new(Selected() ?? throw new InvalidOperationException("No H.264 encoder found in GStreamer."), width, height, bgrx, bitrate);

    /// <summary>The pipeline in gst-launch syntax. Only numbers and fixed strings go into it – nothing from outside.</summary>
    internal static string Describe(string settings, int width, int height, bool bgrx, int bitrate)
    {
        var encoder = string.Format(CultureInfo.InvariantCulture, settings, bitrate, Math.Max(1, bitrate / 1000));
        var format = bgrx ? "BGRx" : "RGBx";
        string[] parts =
        [
            "appsrc name=src is-live=true format=time do-timestamp=true block=false",
            // A nominal frame rate: with 0/1 (variable) x264enc holds each frame back until the next one arrives.
            string.Create(CultureInfo.InvariantCulture, $"caps=\"video/x-raw,format={format},width={width},height={height},framerate=30/1\""),
            "! videoconvert ! video/x-raw,format=I420 !",
            encoder,
            "! video/x-h264,stream-format=byte-stream,alignment=au ! appsink name=sink sync=false async=false max-buffers=8",
        ];
        return string.Join(' ', parts);
    }

    /// <summary>Encodes one frame (4 bytes per pixel, rows <paramref name="stride"/> apart, at least Width × Height).</summary>
    /// <returns>The access unit; throws <see cref="InvalidOperationException"/> if the encoder failed or stalled.</returns>
    public byte[] Encode(nint pixels, int stride, out bool keyframe)
    {
        ObjectDisposedException.ThrowIf(_pipeline == 0, this);
        var rowBytes = Width * 4;
        if (pixels == 0 || stride < rowBytes)
        {
            throw new ArgumentException("The frame is smaller than the encoder.", nameof(stride));
        }

        var buffer = GStreamerNative.BufferNewAllocate(0, (nuint)(rowBytes * Height), 0);
        if (buffer == 0)
        {
            throw new InvalidOperationException("GStreamer could not allocate a frame buffer.");
        }

        if (stride == rowBytes)
        {
            _ = GStreamerNative.BufferFill(buffer, 0, pixels, (nuint)(rowBytes * Height));
        }
        else
        {
            for (var y = 0; y < Height; y++)
            {
                _ = GStreamerNative.BufferFill(buffer, (nuint)(y * rowBytes), pixels + ((nint)y * stride), (nuint)rowBytes);
            }
        }

        if (GStreamerNative.AppSrcPushBuffer(_source, buffer) != GStreamerNative.FlowOk)
        {
            throw new InvalidOperationException("The H.264 pipeline refused the frame.");
        }

        var sample = GStreamerNative.AppSinkTryPullSample(_sink, (ulong)FrameTimeout.Ticks * 100);
        if (sample == 0)
        {
            // Never return an older frame later: the caller drops this encoder and starts again with a keyframe.
            throw new InvalidOperationException("The H.264 encoder produced no frame in time.");
        }

        try
        {
            var data = Extract(GStreamerNative.SampleGetBuffer(sample));
            keyframe = AnnexB.HasNal(data, 5); // IDR slice
            return data;
        }
        finally
        {
            GStreamerNative.MiniObjectUnref(sample);
        }
    }

    public void Dispose()
    {
        if (_pipeline != 0)
        {
            _ = GStreamerNative.ElementSetState(_pipeline, GStreamerNative.StateNull);
        }

        foreach (var element in new[] { _source, _sink, _pipeline })
        {
            if (element != 0)
            {
                GStreamerNative.ObjectUnref(element);
            }
        }

        (_source, _sink, _pipeline) = (0, 0, 0);
    }

    public override string ToString() => $"{_settings.Split(' ')[0]} {Width}x{Height}";

    private static unsafe byte[] Extract(nint buffer)
    {
        if (buffer == 0)
        {
            throw new InvalidOperationException("The H.264 encoder produced an empty sample.");
        }

        var size = GStreamerNative.BufferGetSize(buffer);
        if (size == 0 || size > int.MaxValue)
        {
            throw new InvalidOperationException("The H.264 encoder produced no data.");
        }

        var data = new byte[(int)size];
        fixed (byte* target = data)
        {
            if (GStreamerNative.BufferExtract(buffer, 0, (nint)target, size) != size)
            {
                throw new InvalidOperationException("The H.264 frame could not be read.");
            }
        }

        return data;
    }

    private static string? Selected()
    {
        lock (SelectGate)
        {
            if (_selected is null && (_selectedAt is not { } at || Environment.TickCount64 - at >= RetryInterval.TotalMilliseconds))
            {
                _selected = SelectEncoder();
                _selectedAt = Environment.TickCount64;
            }

            return _selected;
        }
    }

    /// <summary>Initializes GStreamer and returns the settings of the first candidate that encodes a test frame.</summary>
    private static string? SelectEncoder()
    {
        try
        {
            if (!GStreamerNative.InitCheck(0, 0, out var error))
            {
                if (error != 0)
                {
                    GStreamerNative.ErrorFree(error);
                }

                return null;
            }
        }
        catch (Exception ex) when (ex is DllNotFoundException or EntryPointNotFoundException)
        {
            return null; // no GStreamer
        }

        foreach (var (element, settings) in Candidates)
        {
            var factory = GStreamerNative.ElementFactoryFind(element);
            if (factory == 0)
            {
                continue;
            }

            GStreamerNative.ObjectUnref(factory);
            if (Works(settings))
            {
                return settings;
            }
        }

        return null;
    }

    private static unsafe bool Works(string settings)
    {
        const int Size = 64;
        try
        {
            using var encoder = new GStreamerH264Encoder(settings, Size, Size, bgrx: true, 200_000);
            var pixels = new byte[Size * Size * 4];
            fixed (byte* frame = pixels)
            {
                return encoder.Encode((nint)frame, Size * 4, out var keyframe).Length > 0 && keyframe;
            }
        }
        catch (Exception ex) when (ex is InvalidOperationException or DllNotFoundException or EntryPointNotFoundException)
        {
            return false;
        }
    }

    private void Start(string description)
    {
        _pipeline = GStreamerNative.ParseLaunch(description, out var error);
        if (error != 0)
        {
            // Also set for recoverable problems (e.g. an unknown property): treat every one as "does not work here".
            GStreamerNative.ErrorFree(error);
            throw new InvalidOperationException("The H.264 pipeline could not be built.");
        }

        if (_pipeline == 0)
        {
            throw new InvalidOperationException("The H.264 pipeline could not be built.");
        }

        _source = GStreamerNative.BinGetByName(_pipeline, "src");
        _sink = GStreamerNative.BinGetByName(_pipeline, "sink");
        if (_source == 0 || _sink == 0
            || GStreamerNative.ElementSetState(_pipeline, GStreamerNative.StatePlaying) == GStreamerNative.StateChangeFailure)
        {
            throw new InvalidOperationException("The H.264 pipeline could not be started.");
        }
    }
}
