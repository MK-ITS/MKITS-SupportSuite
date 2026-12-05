// SPDX-License-Identifier: AGPL-3.0-only
// Copyright (C) MK-ITSolutions and contributors

using System.Runtime.InteropServices;

namespace MKITS.SupportSuite.Agent.Linux.Native;

/// <summary>MIT-SHM (libXext.so.6) and the System V shared memory calls it needs (libc).</summary>
internal static unsafe partial class XShmNative
{
    private const string LibXext = "libXext.so.6";
    private const string LibX11 = "libX11.so.6";
    private const string Libc = "libc.so.6";

    internal const int IpcPrivate = 0;
    internal const int IpcCreat = 0x200;
    internal const int IpcRmid = 0;
    internal const int OwnerReadWrite = 0x180; // 0600: no other local user can read the screen from the segment

    /// <summary><c>XShmSegmentInfo</c> (LP64). Xlib keeps a pointer to it in the image, so it lives in native memory.</summary>
    [StructLayout(LayoutKind.Sequential)]
    internal struct SegmentInfo
    {
        public nuint ShmSeg;
        public int ShmId;
        public nint ShmAddr;
        public int ReadOnly;
    }

    [LibraryImport(LibXext)]
    [return: MarshalAs(UnmanagedType.Bool)]
    internal static partial bool XShmQueryExtension(nint display);

    [LibraryImport(LibXext)]
    internal static partial nint XShmCreateImage(nint display, nint visual, uint depth, int format, nint data, SegmentInfo* info, uint width, uint height);

    [LibraryImport(LibXext)]
    [return: MarshalAs(UnmanagedType.Bool)]
    internal static partial bool XShmAttach(nint display, SegmentInfo* info);

    [LibraryImport(LibXext)]
    [return: MarshalAs(UnmanagedType.Bool)]
    internal static partial bool XShmDetach(nint display, SegmentInfo* info);

    [LibraryImport(LibXext)]
    [return: MarshalAs(UnmanagedType.Bool)]
    internal static partial bool XShmGetImage(nint display, nuint drawable, nint image, int x, int y, nuint planeMask);

    [LibraryImport(LibX11)]
    internal static partial nint XDefaultVisual(nint display, int screen);

    [LibraryImport(LibX11)]
    internal static partial int XDefaultDepth(nint display, int screen);

    [LibraryImport(Libc, EntryPoint = "shmget", SetLastError = true)]
    internal static partial int ShmGet(int key, nuint size, int flags);

    [LibraryImport(Libc, EntryPoint = "shmat", SetLastError = true)]
    internal static partial nint ShmAt(int id, nint address, int flags);

    [LibraryImport(Libc, EntryPoint = "shmdt", SetLastError = true)]
    internal static partial int ShmDt(nint address);

    [LibraryImport(Libc, EntryPoint = "shmctl", SetLastError = true)]
    internal static partial int ShmCtl(int id, int command, nint buffer);
}
