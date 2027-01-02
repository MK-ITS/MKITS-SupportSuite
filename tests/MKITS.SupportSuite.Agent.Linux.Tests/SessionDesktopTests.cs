// SPDX-License-Identifier: AGPL-3.0-only
// Copyright (C) MK-ITSolutions and contributors

using System.Diagnostics;
using System.Globalization;
using System.Security.Cryptography;
using System.Text;
using MKITS.SupportSuite.Agent.Linux.Native;
using MKITS.SupportSuite.Agent.Linux.Permanent;
using MKITS.SupportSuite.Agent.Linux.Platform;

namespace MKITS.SupportSuite.Agent.Linux.Tests;

/// <summary>
/// The service's access to the user's X server: an Xvfb with access control (<c>-auth</c>) stands in for the user's
/// display; the cookie is passed explicitly, as the service does it, and a lost X server must not end the process.
/// </summary>
public sealed class SessionDesktopTests : IDisposable
{
    private static int _nextDisplay;

    private readonly string _authFile = Path.GetTempFileName();
    private readonly byte[] _cookie = RandomNumberGenerator.GetBytes(16);
    private readonly string _display;
    private readonly Process _server;
    private readonly StringBuilder _serverLog = new();

    public SessionDesktopTests()
    {
        // A fresh display number per test: a killed Xvfb may leave its lock file behind.
        var number = 200 + ((Environment.ProcessId % 50) * 10) + Interlocked.Increment(ref _nextDisplay);
        _display = ":" + number.ToString(CultureInfo.InvariantCulture);
        File.WriteAllBytes(_authFile, XAuthority.Write(
            [new XAuthorityEntry(XAuthority.FamilyLocal, Encoding.ASCII.GetBytes(Environment.MachineName), number.ToString(CultureInfo.InvariantCulture), XAuthority.MitMagicCookie, _cookie)]));
        _server = Process.Start(new ProcessStartInfo("/usr/bin/Xvfb", $"{_display} -auth {_authFile} -screen 0 800x600x24 -nolisten tcp -noreset")
        {
            RedirectStandardError = true,
            UseShellExecute = false,
        }) ?? throw new InvalidOperationException("Xvfb is not available – install xvfb.");
        _server.ErrorDataReceived += (_, e) =>
        {
            lock (_serverLog)
            {
                _serverLog.AppendLine(e.Data);
            }
        };
        _server.BeginErrorReadLine();

        // -noreset: without it Xvfb resets when the probe disconnects and refuses connections for a moment.
        // Xvfb can take many seconds to start on a busy CI runner (all test projects run in parallel).
        for (var i = 0; i < 300; i++)
        {
            using var probe = X11Display.OpenSurvivable(_display, _cookie);
            if (probe is not null)
            {
                return;
            }

            Thread.Sleep(100);
        }
    }

    public void Dispose()
    {
        StopServer();
        _server.Dispose();
        File.Delete(_authFile);
    }

    [Fact]
    public void OpenSurvivable_NeedsTheCookie()
    {
        using var withCookie = X11Display.OpenSurvivable(_display, _cookie);
        using var wrongCookie = X11Display.OpenSurvivable(_display, RandomNumberGenerator.GetBytes(16));

        Assert.True(withCookie is not null, Diagnose());
        Assert.Null(wrongCookie);
    }

    [Fact]
    public void LostXServer_MarksTheDisplayBroken_InsteadOfEndingTheProcess()
    {
        using var display = X11Display.OpenSurvivable(_display, _cookie);
        Assert.True(display is not null, Diagnose());

        StopServer();
        using var screen = new X11ScreenSource(display);
        _ = screen.Capture(1, 60, CancellationToken.None); // runs into the I/O error

        Assert.True(display.IsBroken);
    }

    [Fact]
    public void LostXServer_DuringInput_DropsTheRest_InsteadOfCrashing()
    {
        // Xlib keeps collecting requests for a lost connection; the one that does not fit into its buffer (16 KiB, some
        // 140 typed characters) crashed the process.
        using var display = X11Display.OpenSurvivable(_display, _cookie);
        Assert.True(display is not null, Diagnose());
        using var screen = new X11ScreenSource(display);
        var input = new X11InputInjector(display);
        input.Text("a"); // the spare key is found while the X server is there

        StopServer();
        input.Text(new string('x', 4096));
        for (var i = 0; i < 1000; i++)
        {
            input.MovePointer(i, i);
            input.Key("KeyA", down: i % 2 == 0);
        }

        Assert.True(display.IsBroken);
        Assert.Empty(screen.GetMonitors());
    }

    [Fact]
    public void SessionDesktop_FollowsTheSession()
    {
        var time = new ManualTime();
        var session = new LoginSession("2", 1000, "alice", "x11", _display, true, false, "user");
        LoginSession? current = session;
        var resolves = 0;
        using var desktop = new SessionDesktop(
            () => current,
            s =>
            {
                resolves++;
                return (new UserDesktop(s, new UserAccount(1000, 1000, "alice", "/home/alice"), _display, _cookie, new Dictionary<string, string>()), DesktopProblem.None);
            },
            time);

        var monitors = desktop.GetMonitors();
        Assert.True(monitors.Count == 1, Diagnose());
        var monitor = monitors[0];
        Assert.Equal((800, 600), (monitor.Width, monitor.Height));
        Assert.NotNull(desktop.Capture(monitor.Id, 60, CancellationToken.None));
        _ = desktop.GetMonitors();
        Assert.Equal(1, resolves); // connected once, not per call

        time.Advance(TimeSpan.FromSeconds(10));
        _ = desktop.GetMonitors();
        Assert.Equal(1, resolves); // same session: kept

        current = null; // logged out
        Assert.True(SpinWait.SpinUntil(
            () =>
            {
                time.Advance(TimeSpan.FromSeconds(10)); // looked up in the background, with one of the next calls
                return desktop.GetMonitors().Count == 0;
            },
            TimeSpan.FromSeconds(60)));
        desktop.MovePointer(10, 10); // dropped, no exception

        current = session with { Id = "3" }; // logged in again
        time.Advance(TimeSpan.FromSeconds(10));
        Assert.Single(desktop.GetMonitors());
        Assert.Equal(2, resolves);
    }

    [Fact]
    public void SessionDesktop_GoesOn_WhileLogindDoesNotAnswer()
    {
        var time = new ManualTime();
        var session = new LoginSession("2", 1000, "alice", "x11", _display, true, false, "user");
        using var answer = new ManualResetEventSlim();
        using var asked = new ManualResetEventSlim();
        var lookups = 0;
        using var desktop = new SessionDesktop(
            () =>
            {
                if (Interlocked.Increment(ref lookups) > 1)
                {
                    asked.Set();
                    answer.Wait(TimeSpan.FromSeconds(60));
                }

                return session;
            },
            s => (new UserDesktop(s, new UserAccount(1000, 1000, "alice", "/home/alice"), _display, _cookie, new Dictionary<string, string>()), DesktopProblem.None),
            time);
        var monitor = Assert.Single(desktop.GetMonitors());

        time.Advance(TimeSpan.FromSeconds(10));
        for (var i = 0; i < 5; i++)
        {
            Assert.NotNull(desktop.Capture(monitor.Id, 60, CancellationToken.None)); // would wait a minute for the answer
        }

        Assert.True(asked.Wait(TimeSpan.FromSeconds(60)));
        Assert.Equal(2, Volatile.Read(ref lookups)); // one at a time
        answer.Set();
        Assert.Single(desktop.GetMonitors());
    }

    [Fact]
    public void SessionDesktop_WithNobodyLoggedOn_AsksOnlyNowAndThen()
    {
        var time = new ManualTime();
        var lookups = 0;
        using var desktop = new SessionDesktop(
            () =>
            {
                lookups++;
                return null;
            },
            _ => (null, DesktopProblem.NoDisplay),
            time);

        for (var i = 0; i < 50; i++)
        {
            Assert.Null(desktop.Capture(0, 60, CancellationToken.None)); // a viewer waits: ten and more a second
            desktop.MovePointer(i, i);
        }

        Assert.Equal(1, lookups);
        time.Advance(TimeSpan.FromSeconds(3));
        Assert.Empty(desktop.GetMonitors());
        Assert.Equal(2, lookups);
    }

    /// <summary>Why the display could not be opened (for CI logs).</summary>
    private string Diagnose()
    {
        string log;
        lock (_serverLog)
        {
            log = _serverLog.ToString();
        }

        var socket = File.Exists("/tmp/.X11-unix/X" + _display[1..]);
        return $"display {_display}, socket: {socket}, Xvfb exited: {_server.HasExited}, libX11 exit handler: {X11Native.TrySetIoErrorExitHandlerAvailable}, Xvfb log: {log}";
    }

    private void StopServer()
    {
        if (!_server.HasExited)
        {
            _ = LibcNative.Kill(_server.Id, 15); // SIGTERM: Xvfb removes its lock file and socket
            if (!_server.WaitForExit(5000))
            {
                _server.Kill();
            }
        }
    }

    private sealed class ManualTime : TimeProvider
    {
        private DateTimeOffset _now = new(2026, 1, 1, 0, 0, 0, TimeSpan.Zero);

        public override DateTimeOffset GetUtcNow() => _now;

        public override long TimestampFrequency => TimeSpan.TicksPerSecond;

        public override long GetTimestamp() => _now.Ticks;

        public void Advance(TimeSpan by) => _now += by;
    }
}
