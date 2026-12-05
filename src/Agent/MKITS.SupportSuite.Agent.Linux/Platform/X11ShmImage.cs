// SPDX-License-Identifier: AGPL-3.0-only
// Copyright (C) MK-ITSolutions and contributors

using System.Runtime.InteropServices;
using MKITS.SupportSuite.Agent.Linux.Native;

namespace MKITS.SupportSuite.Agent.Linux.Platform;

/// <summary>
/// A capture buffer the X server writes into directly (MIT-SHM): one copy less than <c>XGetImage</c>, which sends the
/// pixels over the socket. Only for local X servers that accept our segment – otherwise <see cref="TryCreate"/> returns
/// <c>null</c> and the caller keeps using <c>XGetImage</c>. All calls must run under <see cref="X11Display.Gate"/>.
/// </summary>
internal sealed unsafe class X11ShmImage : IDisposable
{
    private static readonly int DataOffset = (int)Marshal.OffsetOf<X11Native.XImage>(nameof(X11Native.XImage.Data));

    private readonly X11Display _display;
    private XShmNative.SegmentInfo* _info;
    private nint _image;
    private bool _attached;
    private bool _removed;

    private X11ShmImage(X11Display display, int width, int height)
    {
        _display = display;
        Width = width;
        Height = height;
    }

    public int Width { get; }

    public int Height { get; }

    /// <summary>A shared image of the given size, or <c>null</c> if MIT-SHM is not usable with this display.</summary>
    public static X11ShmImage? TryCreate(X11Display display, int width, int height)
    {
        ArgumentNullException.ThrowIfNull(display);
        var image = new X11ShmImage(display, width, height);
        try
        {
            if (image.Setup())
            {
                return image;
            }
        }
        catch (Exception ex) when (ex is DllNotFoundException or EntryPointNotFoundException)
        {
            // no libXext
        }

        image.Dispose();
        return null;
    }

    /// <summary>Copies the screen area at (x, y) into the segment; the pixels stay valid until the next capture.</summary>
    public bool Capture(int x, int y, out nint pixels, out int stride, out bool bgrx)
    {
        (pixels, stride, bgrx) = (0, 0, false);
        if (_image == 0 || _display.IsBroken
            || !XShmNative.XShmGetImage(_display.Handle, _display.Root, _image, x, y, nuint.MaxValue))
        {
            return false;
        }

        var info = Marshal.PtrToStructure<X11Native.XImage>(_image);
        (pixels, stride) = (info.Data, info.BytesPerLine);
        bgrx = info.RedMask == 0xFF0000 && info.BlueMask == 0xFF && info.ByteOrder == 0 /* LSBFirst */;
        return true;
    }

    public void Dispose()
    {
        if (_attached && !_display.IsBroken)
        {
            _ = XShmNative.XShmDetach(_display.Handle, _info);
            _ = X11Native.XSync(_display.Handle, 0);
        }

        if (_image != 0)
        {
            Marshal.WriteIntPtr(_image, DataOffset, 0); // the segment is not Xlib's to free
            _ = X11Native.XDestroyImage(_image);
            _image = 0;
        }

        if (_info != null)
        {
            if (_info->ShmAddr != -1)
            {
                _ = XShmNative.ShmDt(_info->ShmAddr);
            }

            if (_info->ShmId >= 0 && !_removed)
            {
                _ = XShmNative.ShmCtl(_info->ShmId, XShmNative.IpcRmid, 0);
            }

            NativeMemory.Free(_info);
            _info = null;
        }

        _attached = false;
    }

    private bool Setup()
    {
        var handle = _display.Handle;
        if (Width <= 0 || Height <= 0 || _display.IsBroken || !XShmNative.XShmQueryExtension(handle) || _display.IsBroken)
        {
            return false; // never talk to a connection whose X server is gone: Xlib may end the process
        }

        var depth = XShmNative.XDefaultDepth(handle, _display.Screen);
        if (depth is not (24 or 32))
        {
            return false;
        }

        _info = (XShmNative.SegmentInfo*)NativeMemory.AllocZeroed((nuint)sizeof(XShmNative.SegmentInfo));
        _info->ShmId = -1;
        _info->ShmAddr = -1;
        _image = XShmNative.XShmCreateImage(
            handle, XShmNative.XDefaultVisual(handle, _display.Screen), (uint)depth, X11Native.ZPixmap, 0, _info, (uint)Width, (uint)Height);
        if (_image == 0)
        {
            return false;
        }

        var layout = Marshal.PtrToStructure<X11Native.XImage>(_image);
        if (layout.BitsPerPixel != 32 || layout.BytesPerLine < Width * 4)
        {
            return false;
        }

        _info->ShmId = XShmNative.ShmGet(XShmNative.IpcPrivate, (nuint)((long)layout.BytesPerLine * layout.Height), XShmNative.IpcCreat | XShmNative.OwnerReadWrite);
        if (_info->ShmId < 0)
        {
            return false;
        }

        _info->ShmAddr = XShmNative.ShmAt(_info->ShmId, 0, 0);
        if (_info->ShmAddr == -1)
        {
            return false;
        }

        Marshal.WriteIntPtr(_image, DataOffset, _info->ShmAddr);
        _info->ReadOnly = 0; // the server writes the pixels into it

        // XShmAttach fails asynchronously (e.g. the X server runs as another user and may not open our 0600 segment):
        // a round trip shows whether the quiet error handler counted an error.
        var errors = X11Display.Errors;
        if (_display.IsBroken)
        {
            return false;
        }

        _attached = XShmNative.XShmAttach(handle, _info);
        if (_display.IsBroken)
        {
            return false; // Dispose skips the detach on a broken display
        }

        _ = X11Native.XSync(handle, 0);
        if (!_attached || X11Display.Errors != errors || _display.IsBroken)
        {
            _attached = false;
            return false;
        }

        // Removed now, freed when both sides detached – nothing is left behind if the agent dies.
        _removed = XShmNative.ShmCtl(_info->ShmId, XShmNative.IpcRmid, 0) == 0;
        return true;
    }
}
