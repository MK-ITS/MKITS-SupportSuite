// SPDX-License-Identifier: AGPL-3.0-only
// Copyright (C) MK-ITSolutions and contributors

using System.Runtime.InteropServices;

namespace MKITS.SupportSuite.Agent.Linux.Native;

/// <summary>Xlib, XTest and XRandR (libX11.so.6, libXtst.so.6, libXrandr.so.2). Only what the agent needs.</summary>
internal static partial class X11Native
{
    private const string LibX11 = "libX11.so.6";
    private const string LibXtst = "libXtst.so.6";
    private const string LibXrandr = "libXrandr.so.2";

    internal const int ZPixmap = 2;
    internal const ulong AllPlanes = ulong.MaxValue;

    /// <summary>Looked up once: libX11 stays loaded for the process anyway (the P/Invokes below use it).</summary>
    private static readonly Lazy<nint> SetIoErrorExitHandlerExport = new(() =>
    {
        if (!NativeLibrary.TryLoad(LibX11, out var library))
        {
            return 0;
        }

        if (NativeLibrary.TryGetExport(library, "XSetIOErrorExitHandler", out var export))
        {
            return export;
        }

        NativeLibrary.Free(library);
        return 0;
    });

    /// <summary>Prefix of <c>XImage</c> (LP64 layout, x86_64 and arm64).</summary>
    [StructLayout(LayoutKind.Sequential)]
    internal struct XImage
    {
        public int Width;
        public int Height;
        public int XOffset;
        public int Format;
        public nint Data;
        public int ByteOrder;
        public int BitmapUnit;
        public int BitmapBitOrder;
        public int BitmapPad;
        public int Depth;
        public int BytesPerLine;
        public int BitsPerPixel;
        public nuint RedMask;
        public nuint GreenMask;
        public nuint BlueMask;
    }

    /// <summary><c>XRRMonitorInfo</c> (LP64).</summary>
    [StructLayout(LayoutKind.Sequential)]
    internal struct XRRMonitorInfo
    {
        public nuint Name;
        public int Primary;
        public int Automatic;
        public int OutputCount;
        public int X;
        public int Y;
        public int Width;
        public int Height;
        public int MillimeterWidth;
        public int MillimeterHeight;
        public nint Outputs;
    }

    /// <summary>Prefix of <c>XWindowAttributes</c>.</summary>
    [StructLayout(LayoutKind.Sequential)]
    internal struct XWindowAttributesPrefix
    {
        public int X;
        public int Y;
        public int Width;
        public int Height;
    }

    [LibraryImport(LibX11)]
    internal static partial int XInitThreads();

    /// <summary>Replaces the default handler, which would terminate the process on any protocol error.</summary>
    [LibraryImport(LibX11)]
    internal static unsafe partial nint XSetErrorHandler(delegate* unmanaged[Cdecl]<nint, nint, int> handler);

    /// <summary>
    /// Called when the connection to the X server is lost (e.g. the user logged out). Xlib then calls the display's
    /// exit handler, which terminates the process unless replaced (<see cref="TrySetIoErrorExitHandler"/>).
    /// </summary>
    [LibraryImport(LibX11)]
    internal static unsafe partial nint XSetIOErrorHandler(delegate* unmanaged[Cdecl]<nint, int> handler);

    /// <summary>
    /// Authorization for the following <see cref="XOpenDisplay"/> calls instead of <c>$XAUTHORITY</c> (the system service
    /// uses the cookie of the user's X server). <c>null</c>/0 restores the default lookup.
    /// </summary>
    [LibraryImport(LibX11)]
    internal static partial void XSetAuthorization(byte[]? name, int nameLength, byte[]? data, int dataLength);

    [LibraryImport(LibX11, StringMarshalling = StringMarshalling.Utf8)]
    internal static partial nint XOpenDisplay(string? name);

    /// <summary>
    /// <c>XSetIOErrorExitHandler</c> (libX11 ≥ 1.7): a handler that returns instead of exiting, so a lost X server does
    /// not kill a long-running process. Returns <c>false</c> on older libX11 (then the process exits and systemd restarts it).
    /// </summary>
    /// <summary>Whether this libX11 has <c>XSetIOErrorExitHandler</c> (diagnostics).</summary>
    internal static bool TrySetIoErrorExitHandlerAvailable => SetIoErrorExitHandlerExport.Value != 0;

    internal static unsafe bool TrySetIoErrorExitHandler(nint display, delegate* unmanaged[Cdecl]<nint, nint, void> handler)
    {
        var export = SetIoErrorExitHandlerExport.Value;
        if (export == 0)
        {
            return false;
        }

        ((delegate* unmanaged[Cdecl]<nint, delegate* unmanaged[Cdecl]<nint, nint, void>, nint, void>)export)(display, handler, 0);
        return true;
    }

    [LibraryImport(LibX11)]
    internal static partial int XCloseDisplay(nint display);

    [LibraryImport(LibX11)]
    internal static partial nuint XDefaultRootWindow(nint display);

    [LibraryImport(LibX11)]
    internal static partial int XDisplayWidth(nint display, int screen);

    [LibraryImport(LibX11)]
    internal static partial int XDisplayHeight(nint display, int screen);

    [LibraryImport(LibX11)]
    internal static partial int XDefaultScreen(nint display);

    [LibraryImport(LibX11)]
    internal static partial nint XGetImage(nint display, nuint drawable, int x, int y, uint width, uint height, ulong planeMask, int format);

    [LibraryImport(LibX11)]
    internal static partial int XDestroyImage(nint image);

    [LibraryImport(LibX11)]
    internal static partial int XFlush(nint display);

    [LibraryImport(LibX11)]
    internal static partial int XSync(nint display, int discard);

    [LibraryImport(LibX11)]
    internal static partial int XFree(nint data);

    [LibraryImport(LibX11)]
    internal static partial nint XGetAtomName(nint display, nuint atom);

    [LibraryImport(LibX11)]
    internal static partial byte XKeysymToKeycode(nint display, nuint keysym);

    [LibraryImport(LibX11)]
    internal static partial int XDisplayKeycodes(nint display, out int minKeycode, out int maxKeycode);

    [LibraryImport(LibX11)]
    internal static partial nint XGetKeyboardMapping(nint display, byte firstKeycode, int count, out int keysymsPerKeycode);

    [LibraryImport(LibX11)]
    internal static partial int XChangeKeyboardMapping(nint display, int firstKeycode, int keysymsPerKeycode, nuint[] keysyms, int count);

    internal const int MappingNotify = 34;
    internal const uint UseCoreKeyboard = 0x100; // XkbUseCoreKbd

    /// <summary><c>XkbStateRec</c>.</summary>
    [StructLayout(LayoutKind.Sequential)]
    internal struct XkbState
    {
        public byte Group;
        public byte LockedGroup;
        public ushort BaseGroup;
        public ushort LatchedGroup;
        public byte Modifiers;
        public byte BaseModifiers;
        public byte LatchedModifiers;
        public byte LockedModifiers;
        public byte CompatState;
        public byte GrabModifiers;
        public byte CompatGrabModifiers;
        public byte LookupModifiers;
        public byte CompatLookupModifiers;
        public ushort PointerButtons;
    }

    [LibraryImport(LibX11)]
    internal static partial int XPending(nint display);

    /// <summary><paramref name="xevent"/>: at least 24 longs (<c>XEvent</c>).</summary>
    [LibraryImport(LibX11)]
    internal static unsafe partial int XNextEvent(nint display, long* xevent);

    [LibraryImport(LibX11)]
    internal static unsafe partial int XRefreshKeyboardMapping(long* mappingEvent);

    [LibraryImport(LibX11)]
    internal static partial int XkbGetState(nint display, uint device, out XkbState state);

    [LibraryImport(LibX11)]
    internal static partial uint XkbKeysymToModifiers(nint display, nuint keysym);

    /// <summary>The keysym a key gives with the modifiers (and, in bits 13 and 14, the layout) in <paramref name="state"/>.</summary>
    [LibraryImport(LibX11)]
    [return: MarshalAs(UnmanagedType.Bool)]
    internal static partial bool XkbLookupKeySym(nint display, byte keycode, uint state, out uint unusedModifiers, out nuint keysym);

    /// <summary>Which button number the physical buttons 1, 2, … count as.</summary>
    [LibraryImport(LibX11)]
    internal static partial int XGetPointerMapping(nint display, [Out] byte[] map, int length);

    [LibraryImport(LibX11)]
    [return: MarshalAs(UnmanagedType.Bool)]
    internal static partial bool XQueryPointer(
        nint display, nuint window, out nuint root, out nuint child, out int rootX, out int rootY, out int winX, out int winY, out uint mask);

    [LibraryImport(LibXtst)]
    [return: MarshalAs(UnmanagedType.Bool)]
    internal static partial bool XTestQueryExtension(nint display, out int eventBase, out int errorBase, out int major, out int minor);

    [LibraryImport(LibXtst)]
    internal static partial int XTestFakeMotionEvent(nint display, int screen, int x, int y, nuint delay);

    [LibraryImport(LibXtst)]
    internal static partial int XTestFakeButtonEvent(nint display, uint button, [MarshalAs(UnmanagedType.Bool)] bool isPress, nuint delay);

    [LibraryImport(LibXtst)]
    internal static partial int XTestFakeKeyEvent(nint display, uint keycode, [MarshalAs(UnmanagedType.Bool)] bool isPress, nuint delay);

    [LibraryImport(LibXrandr)]
    [return: MarshalAs(UnmanagedType.Bool)]
    internal static partial bool XRRQueryExtension(nint display, out int eventBase, out int errorBase);

    [LibraryImport(LibXrandr)]
    internal static partial nint XRRGetMonitors(nint display, nuint window, [MarshalAs(UnmanagedType.Bool)] bool getActive, out int count);

    [LibraryImport(LibXrandr)]
    internal static partial void XRRFreeMonitors(nint monitors);
}
