// SPDX-License-Identifier: AGPL-3.0-only
// Copyright (C) MK-ITSolutions and contributors

using System.Runtime.InteropServices;
using MKITS.SupportSuite.Agent.Windows.Elevation;
using MKITS.SupportSuite.Agent.Windows.Platform;
using MKITS.SupportSuite.Common.Protocol.V0;

namespace MKITS.SupportSuite.Agent.Windows.Tests;

public sealed class DesktopThreadTests
{
    /// <summary>
    /// Windows refuses to move a thread to another desktop once it owns a window or a hook – also a hidden one that a
    /// library created. The helper would then stay on the normal desktop and see neither UAC prompts nor the lock screen.
    /// </summary>
    [Theory]
    [InlineData(ApartmentState.STA)]
    [InlineData(ApartmentState.MTA)]
    public async Task AfterCapturingAndEncoding_TheThreadCanStillSwitchDesktops(ApartmentState apartment)
    {
        var other = CreateDesktop($"mkits-test-{Guid.NewGuid():N}", 0, 0, 0, GenericAll, 0);
        Assert.True(other != 0, $"CreateDesktop failed: {Marshal.GetLastPInvokeError()}");
        using var screen = new DesktopScreenSource();
        using var thread = new DesktopThread(apartment);

        var captured = await thread.InvokeAsync(() =>
        {
            thread.FollowInputDesktop();
            var input = new SendInputInjector();
            input.Text(string.Empty);
            foreach (var monitor in screen.GetMonitors())
            {
                _ = screen.Capture(monitor.Id, 60, CancellationToken.None);
                _ = screen.CaptureStream(monitor.Id, "v1", VideoCodec.H264, 60, keyframe: true, CancellationToken.None);
            }

            return screen.GetMonitors().Count;
        });
        var (switched, error) = await thread.InvokeAsync(() =>
        {
            var ok = thread.SwitchTo(other);
            return (ok, Marshal.GetLastPInvokeError());
        });

        Assert.True(switched, $"SetThreadDesktop failed with {error} after capturing {captured} monitor(s)");
    }

    private const uint GenericAll = 0x10000000;

    [DllImport("user32.dll", EntryPoint = "CreateDesktopW", CharSet = CharSet.Unicode, SetLastError = true)]
    [DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
    private static extern nint CreateDesktop(string name, nint device, nint deviceMode, uint flags, uint access, nint security);
}
