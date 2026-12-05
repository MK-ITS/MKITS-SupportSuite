// SPDX-License-Identifier: AGPL-3.0-only
// Copyright (C) MK-ITSolutions and contributors

using System.Runtime.InteropServices;

namespace MKITS.SupportSuite.Agent.Linux.Native;

/// <summary>
/// The few GStreamer 1.x functions the H.264 encoder needs (ADR-0030). Only exported functions with plain pointer
/// arguments – no GStreamer structs are laid out here, so the binding does not depend on the GStreamer version.
/// </summary>
internal static partial class GStreamerNative
{
    private const string Gst = "libgstreamer-1.0.so.0";
    private const string GstApp = "libgstapp-1.0.so.0";
    private const string GLib = "libglib-2.0.so.0";

    internal const int StateNull = 1;
    internal const int StatePlaying = 4;
    internal const int StateChangeFailure = 0;
    internal const int FlowOk = 0;

    [LibraryImport(Gst, EntryPoint = "gst_init_check")]
    [return: MarshalAs(UnmanagedType.Bool)]
    internal static partial bool InitCheck(nint argc, nint argv, out nint error);

    [LibraryImport(Gst, EntryPoint = "gst_element_factory_find", StringMarshalling = StringMarshalling.Utf8)]
    internal static partial nint ElementFactoryFind(string name);

    [LibraryImport(Gst, EntryPoint = "gst_object_unref")]
    internal static partial void ObjectUnref(nint gstObject);

    [LibraryImport(Gst, EntryPoint = "gst_parse_launch", StringMarshalling = StringMarshalling.Utf8)]
    internal static partial nint ParseLaunch(string description, out nint error);

    [LibraryImport(Gst, EntryPoint = "gst_bin_get_by_name", StringMarshalling = StringMarshalling.Utf8)]
    internal static partial nint BinGetByName(nint bin, string name);

    [LibraryImport(Gst, EntryPoint = "gst_element_set_state")]
    internal static partial int ElementSetState(nint element, int state);

    [LibraryImport(Gst, EntryPoint = "gst_buffer_new_allocate")]
    internal static partial nint BufferNewAllocate(nint allocator, nuint size, nint parameters);

    [LibraryImport(Gst, EntryPoint = "gst_buffer_fill")]
    internal static partial nuint BufferFill(nint buffer, nuint offset, nint source, nuint size);

    [LibraryImport(Gst, EntryPoint = "gst_buffer_extract")]
    internal static partial nuint BufferExtract(nint buffer, nuint offset, nint destination, nuint size);

    [LibraryImport(Gst, EntryPoint = "gst_buffer_get_size")]
    internal static partial nuint BufferGetSize(nint buffer);

    [LibraryImport(Gst, EntryPoint = "gst_sample_get_buffer")]
    internal static partial nint SampleGetBuffer(nint sample);

    /// <summary>Releases buffers and samples (<c>gst_buffer_unref</c>/<c>gst_sample_unref</c> are inline wrappers of it).</summary>
    [LibraryImport(Gst, EntryPoint = "gst_mini_object_unref")]
    internal static partial void MiniObjectUnref(nint miniObject);

    /// <summary>Takes ownership of <paramref name="buffer"/>, whatever it returns.</summary>
    [LibraryImport(GstApp, EntryPoint = "gst_app_src_push_buffer")]
    internal static partial int AppSrcPushBuffer(nint appSource, nint buffer);

    /// <summary>Waits at most <c>timeout</c> nanoseconds for the next encoded sample; 0 if none came.</summary>
    [LibraryImport(GstApp, EntryPoint = "gst_app_sink_try_pull_sample")]
    internal static partial nint AppSinkTryPullSample(nint appSink, ulong timeout);

    [LibraryImport(GLib, EntryPoint = "g_error_free")]
    internal static partial void ErrorFree(nint error);
}
