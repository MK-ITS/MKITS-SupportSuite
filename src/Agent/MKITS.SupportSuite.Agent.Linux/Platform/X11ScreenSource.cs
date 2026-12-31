// SPDX-License-Identifier: AGPL-3.0-only
// Copyright (C) MK-ITSolutions and contributors

using System.Globalization;
using System.Runtime.InteropServices;
using MKITS.SupportSuite.Agent.Core.Features;
using MKITS.SupportSuite.Agent.Linux.Native;
using MKITS.SupportSuite.Common.Protocol.V0;

namespace MKITS.SupportSuite.Agent.Linux.Platform;

/// <summary>
/// Screen capture on X11 – per monitor into a shared-memory image (MIT-SHM) where the X server allows it, else with
/// <c>XGetImage</c> – with JPEG encoding (libjpeg-turbo) or an H.264 stream through GStreamer (ADR-0030). Monitors
/// come from XRandR; without it the whole screen is one monitor. Wayland sessions need the portal source.
/// </summary>
/// <param name="display">The X connection (owned by the caller, disposed after this source).</param>
/// <param name="sharedMemory">Use MIT-SHM if possible (tests switch it off to compare).</param>
/// <param name="control">
/// Another connection to the same X server to ask for the monitors (default: <paramref name="display"/>). Every mouse
/// event asks for them, and on the first connection it would wait until a picture is captured and encoded.
/// </param>
internal sealed class X11ScreenSource(X11Display display, bool sharedMemory = true, X11Display? control = null) : IScreenSource, IDisposable
{
    private readonly X11Display _control = control ?? display;

    /// <summary>Failed shared-memory captures in a row (e.g. during a resolution change) before it is given up.</summary>
    private const int MaxSharedMemoryFailures = 3;

    private readonly JpegEncoder _encoder = new();
    private readonly H264Streams _streams = new();
    private readonly Dictionary<uint, X11ShmImage> _shared = [];
    private bool _sharedMemory = sharedMemory;
    private int _sharedFailures;

    /// <summary>Whether shared memory is still in use and a shared image is set up (for tests and diagnostics).</summary>
    internal bool UsesSharedMemory
    {
        get
        {
            lock (display.Gate)
            {
                return _sharedMemory && _shared.Count > 0;
            }
        }
    }

    public IReadOnlyCollection<VideoCodec> StreamCodecs => H264Streams.Codecs;

    public IReadOnlyList<MonitorDescriptor> GetMonitors()
    {
        lock (_control.Gate)
        {
            if (_control.IsBroken)
            {
                return [];
            }

            var monitors = new List<MonitorDescriptor>();
            nint list = 0;
            try
            {
                list = X11Native.XRRGetMonitors(_control.Handle, _control.Root, getActive: true, out var count);
                for (var i = 0; i < count && list != 0; i++)
                {
                    var info = Marshal.PtrToStructure<X11Native.XRRMonitorInfo>(list + (i * Marshal.SizeOf<X11Native.XRRMonitorInfo>()));
                    // The id is the monitor's name atom (e.g. "HDMI-1"): it stays the same when another monitor is
                    // unplugged, unlike the position in the list.
                    var id = info.Name is > 0 and <= uint.MaxValue ? (uint)info.Name : (uint)(i + 1);
                    monitors.Add(new MonitorDescriptor(
                        id, (i + 1).ToString(CultureInfo.InvariantCulture), info.X, info.Y, info.Width, info.Height, info.Primary != 0));
                }
            }
            catch (DllNotFoundException)
            {
                // no XRandR – fall back to the whole screen
            }
            finally
            {
                if (list != 0)
                {
                    X11Native.XRRFreeMonitors(list);
                }
            }

            if (_control.IsBroken)
            {
                return []; // lost during the request: not "a screen without XRandR"
            }

            if (monitors.Count == 0)
            {
                monitors.Add(new MonitorDescriptor(
                    1, "1", 0, 0, X11Native.XDisplayWidth(_control.Handle, _control.Screen), X11Native.XDisplayHeight(_control.Handle, _control.Screen), true));
            }
            else if (!monitors.Any(m => m.Primary))
            {
                monitors[0] = monitors[0] with { Primary = true };
            }

            return monitors;
        }
    }

    public EncodedFrame? Capture(uint monitorId, int quality, CancellationToken cancellationToken) =>
        WithImage(monitorId, (pixels, width, height, stride, bgrx) =>
            _encoder.Encode(pixels, width, height, stride, bgrx, quality) is { } jpeg
                ? new EncodedFrame(VideoCodec.Jpeg, width, height, jpeg, Keyframe: true)
                : null);

    public EncodedFrame? CaptureStream(uint monitorId, string streamKey, VideoCodec codec, int quality, bool keyframe, CancellationToken cancellationToken) =>
        codec == VideoCodec.H264
            ? WithImage(monitorId, (pixels, width, height, stride, bgrx) =>
                _streams.Encode(streamKey, pixels, width, height, stride, bgrx, quality, keyframe, () =>
                    _encoder.Encode(pixels, width, height, stride, bgrx, quality) is { } jpeg
                        ? new EncodedFrame(VideoCodec.Jpeg, width, height, jpeg, Keyframe: true)
                        : null))
            : null;

    public void ReleaseStream(string streamKey) => _streams.Release(streamKey);

    public void Dispose()
    {
        lock (display.Gate)
        {
            DropSharedImages();
        }

        _streams.Dispose();
        _encoder.Dispose();
    }

    /// <summary>Grabs one monitor and hands its pixels (valid only during the call) to <paramref name="encode"/>.</summary>
    private EncodedFrame? WithImage(uint monitorId, Func<nint, int, int, int, bool, EncodedFrame?> encode)
    {
        if (display.IsBroken)
        {
            return null; // no requests on a connection whose X server is gone – not even for the monitor list
        }

        var monitor = GetMonitors().FirstOrDefault(m => m.Id == monitorId);
        if (monitor is null || monitor.Width <= 0 || monitor.Height <= 0)
        {
            return null;
        }

        lock (display.Gate)
        {
            if (CaptureShared(monitor) is { } shared)
            {
                return encode(shared.Pixels, monitor.Width, monitor.Height, shared.Stride, shared.Bgrx);
            }

            if (display.IsBroken)
            {
                return null; // the X server is gone (e.g. noticed while setting up shared memory)
            }

            var image = X11Native.XGetImage(
                display.Handle, display.Root, monitor.Left, monitor.Top, (uint)monitor.Width, (uint)monitor.Height, X11Native.AllPlanes, X11Native.ZPixmap);
            if (image == 0)
            {
                return null;
            }

            try
            {
                var info = Marshal.PtrToStructure<X11Native.XImage>(image);
                if (info.BitsPerPixel != 32 || info.Data == 0)
                {
                    return null; // 16-bit and paletted visuals are not supported
                }

                var bgrx = info.RedMask == 0xFF0000 && info.BlueMask == 0xFF && info.ByteOrder == 0 /* LSBFirst */;
                return encode(info.Data, info.Width, info.Height, info.BytesPerLine, bgrx);
            }
            finally
            {
                _ = X11Native.XDestroyImage(image);
            }
        }
    }

    /// <summary>The monitor through its shared image (created on first use and after size changes); <c>null</c> to use XGetImage.</summary>
    private (nint Pixels, int Stride, bool Bgrx)? CaptureShared(MonitorDescriptor monitor)
    {
        if (!_sharedMemory)
        {
            return null;
        }

        if (!_shared.TryGetValue(monitor.Id, out var image) || image.Width != monitor.Width || image.Height != monitor.Height)
        {
            image?.Dispose();
            _ = _shared.Remove(monitor.Id);
            image = X11ShmImage.TryCreate(display, monitor.Width, monitor.Height);
            if (image is null)
            {
                _sharedMemory = false; // remote X server, other user's X server or no MIT-SHM: XGetImage from now on
                DropSharedImages();
                return null;
            }

            _shared[monitor.Id] = image;
        }

        if (image.Capture(monitor.Left, monitor.Top, out var pixels, out var stride, out var bgrx))
        {
            _sharedFailures = 0;
            return (pixels, stride, bgrx);
        }

        image.Dispose();
        _ = _shared.Remove(monitor.Id);
        if (++_sharedFailures >= MaxSharedMemoryFailures)
        {
            _sharedMemory = false;
            DropSharedImages();
        }

        return null;
    }

    private void DropSharedImages()
    {
        foreach (var image in _shared.Values)
        {
            image.Dispose();
        }

        _shared.Clear();
    }
}
