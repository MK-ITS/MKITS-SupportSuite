// SPDX-License-Identifier: AGPL-3.0-only
// Copyright (C) MK-ITSolutions and contributors

using MKITS.SupportSuite.Agent.Linux.Wayland;

namespace MKITS.SupportSuite.Agent.Linux.Tests;

/// <summary>PipeWire goes away in the middle of a session (own daemon: it does not come back).</summary>
public sealed class PipeWireLossTests(PipeWireFixture pipewire) : IClassFixture<PipeWireFixture>
{
    [Fact]
    public void LostPipeWire_LeavesNoFrozenPicture()
    {
        Assert.True(pipewire.Available, "pipewire (incl. pw-cli), wireplumber, gst-launch-1.0 (gstreamer1.0-pipewire) and dbus-daemon are needed");
        var capture = Connect();
        using var screen = new WaylandScreenSource([(new PortalStream(1, 0, 0, 320, 240), capture)], () => false);
        Assert.True(capture.WaitForFrame(TimeSpan.FromSeconds(20)), "no frame from the test source");
        Assert.NotNull(screen.Capture(1, 60, CancellationToken.None));
        Assert.Single(screen.GetMonitors());
        Assert.False(screen.Stopped);

        pipewire.StopDaemon();

        Assert.True(SpinWait.SpinUntil(() => screen.Stopped, TimeSpan.FromSeconds(20)), "the loss was not noticed");
        Assert.Empty(screen.GetMonitors());
        Assert.Null(screen.Capture(1, 60, CancellationToken.None));
    }

    private PipeWireCapture Connect()
    {
        // One reconnect: on a busy runner the session manager may link the first stream late.
        var capture = PipeWireCapture.Connect(null, 0, PipeWireFixture.SourceNode, pipewire.Socket)!;
        if (capture.WaitForFrame(TimeSpan.FromSeconds(20)))
        {
            return capture;
        }

        capture.Dispose();
        return PipeWireCapture.Connect(null, 0, PipeWireFixture.SourceNode, pipewire.Socket)!;
    }
}
