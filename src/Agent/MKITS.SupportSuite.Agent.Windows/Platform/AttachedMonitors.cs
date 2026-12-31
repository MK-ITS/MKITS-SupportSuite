// SPDX-License-Identifier: AGPL-3.0-only
// Copyright (C) MK-ITSolutions and contributors

using System.Globalization;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using MKITS.SupportSuite.Agent.Core.Features;
using MKITS.SupportSuite.Agent.Windows.Platform.Capture;
using static MKITS.SupportSuite.Agent.Windows.Native.NativeMethods;

namespace MKITS.SupportSuite.Agent.Windows.Platform;

/// <summary>
/// The monitors as Windows reports them right now. Asked anew every time (a few microseconds), unlike
/// <see cref="Screen.AllScreens"/>: that keeps a copy until a window message says that something changed, which the
/// helper – a SYSTEM process that moves between desktops – should not have to rely on.
/// </summary>
internal static unsafe class AttachedMonitors
{
    public static IReadOnlyList<DesktopDisplay> Current()
    {
        var displays = new List<DesktopDisplay>();
        var handle = GCHandle.Alloc(displays);
        try
        {
            _ = EnumDisplayMonitors(0, 0, &OnMonitor, GCHandle.ToIntPtr(handle));
        }
        finally
        {
            handle.Free();
        }

        return displays;
    }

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

    [UnmanagedCallersOnly(CallConvs = [typeof(CallConvStdcall)])]
    private static int OnMonitor(nint monitor, nint deviceContext, NativeRect* bounds, nint data)
    {
        if (GCHandle.FromIntPtr(data).Target is not List<DesktopDisplay> displays)
        {
            return 0;
        }

        var info = new MonitorInfo { Size = sizeof(MonitorInfo) };
        if (GetMonitorInfo(monitor, &info))
        {
            var name = new string(info.Device);
            var area = info.Monitor;
            displays.Add(new DesktopDisplay(
                new MonitorDescriptor(
                    StableId(name, displays.Count),
                    (displays.Count + 1).ToString(CultureInfo.InvariantCulture), // the viewer shows "primary" itself (localized)
                    area.Left,
                    area.Top,
                    area.Right - area.Left,
                    area.Bottom - area.Top,
                    (info.Flags & MonitorInfoPrimary) != 0),
                name));
        }

        return 1; // go on
    }
}
