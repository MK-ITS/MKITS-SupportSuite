// SPDX-License-Identifier: AGPL-3.0-only
// Copyright (C) MK-ITSolutions and contributors

using MKITS.SupportSuite.Agent.Core.Features;
using MKITS.SupportSuite.Agent.Linux.Native;
using MKITS.SupportSuite.Agent.Linux.Platform;
using MKITS.SupportSuite.Common.Protocol.V0;

namespace MKITS.SupportSuite.Agent.Linux.Tests;

[Collection(XvfbGroup.Name)]
public sealed class X11Tests(XvfbFixture xvfb)
{
    [Fact]
    public void Monitors_AndCapture_ProduceJpegOfTheScreenSize()
    {
        using var screen = new X11ScreenSource(xvfb.RequireDisplay());

        var monitor = Assert.Single(screen.GetMonitors());
        var frame = screen.Capture(monitor.Id, 60, CancellationToken.None);

        Assert.True(monitor.Primary);
        Assert.Equal((1280, 800), (monitor.Width, monitor.Height));
        Assert.NotNull(frame);
        Assert.Equal(VideoCodec.Jpeg, frame.Codec);
        Assert.Equal((1280, 800), (frame.Width, frame.Height));
        Assert.Equal(0xFF, frame.Data[0]); // JPEG SOI marker
        Assert.Equal(0xD8, frame.Data[1]);
    }

    [Fact]
    public void SharedMemoryCapture_IsUsed_AndMatchesXGetImage()
    {
        var display = xvfb.RequireDisplay();
        using var shared = new X11ScreenSource(display);
        using var plain = new X11ScreenSource(display, sharedMemory: false);

        var id = shared.GetMonitors()[0].Id; // the monitor's name atom, not a list position
        var viaShm = shared.Capture(id, 80, CancellationToken.None);
        var again = shared.Capture(id, 80, CancellationToken.None); // the same segment, reused
        var viaGetImage = plain.Capture(id, 80, CancellationToken.None);

        Assert.True(shared.UsesSharedMemory); // Xvfb offers MIT-SHM to local clients
        Assert.False(plain.UsesSharedMemory);
        Assert.NotNull(viaShm);
        Assert.Equal(viaGetImage!.Data, viaShm.Data);
        Assert.Equal(viaShm.Data, again!.Data);
    }

    [Fact]
    public void Capture_UnknownMonitor_ReturnsNull()
    {
        using var screen = new X11ScreenSource(xvfb.RequireDisplay());

        Assert.Null(screen.Capture(uint.MaxValue - 1, 60, CancellationToken.None)); // no such name atom
    }

    [Fact]
    public void MovePointer_MovesTheXPointer()
    {
        var display = xvfb.RequireDisplay();
        var input = new X11InputInjector(display);

        input.MovePointer(321, 123);

        lock (display.Gate)
        {
            Assert.True(X11Native.XQueryPointer(display.Handle, display.Root, out _, out _, out var x, out var y, out _, out _, out _));
            Assert.Equal((321, 123), (x, y));
        }
    }

    [Fact]
    public void KeyCodes_MatchTheServersEvdevKeycodes()
    {
        var display = xvfb.RequireDisplay();
        lock (display.Gate)
        {
            // KeyA → evdev 30 → X keycode 38, which carries the keysym 'a' (0x61) on an evdev keymap.
            Assert.Equal(38, KeyCodes.FromCode("KeyA")!.Value + X11InputInjector.EvdevOffset);
            Assert.Equal(38, X11Native.XKeysymToKeycode(display.Handle, 0x61));
            Assert.Equal(X11Native.XKeysymToKeycode(display.Handle, 0xFF51 /* Left */), KeyCodes.FromCode("ArrowLeft")!.Value + X11InputInjector.EvdevOffset);
        }
    }

    [Theory]
    [InlineData("us", 0)]
    [InlineData("us", 2)]
    [InlineData("de", 1)] // z and y swapped, AltGr for @ and {, dead ^
    [InlineData("us,ru", 0)]
    public void Text_ArrivesInAnApplication_WhateverTheLayoutAndItsPace(string layout, int delayMilliseconds)
    {
        // Each character used to be put onto one spare key and taken off again at once: an application that asked for the
        // meaning of the key a moment later got nothing.
        const string text = "The quick brown fox!\t0123 @{[\\]}~^ zyZY äöüß€ Привет 中文 \U0001F600\nP4ss^w0rd";
        SetLayout(layout);
        try
        {
            using var display = X11Display.Open(xvfb.Name)!;
            var input = new X11InputInjector(display);
            var window = new X11TextWindow(xvfb.Name!, TimeSpan.FromMilliseconds(delayMilliseconds));

            input.Text(text);
            input.Text("again €"); // with what is on the keys already
            Thread.Sleep(delayMilliseconds * 300);
            Escape(input);

            Assert.Equal(text + "again €", window.WaitForEnd().Text);
            input.Release();
        }
        finally
        {
            SetLayout("us");
        }
    }

    [Fact]
    public void Text_RightAfterALayoutChange_ArrivesEveryTime()
    {
        // Applications load the keymap anew then. A keymap that changed between the characters got lost most of the time.
        for (var i = 0; i < 8; i++)
        {
            SetLayout("us");
            using var display = X11Display.Open(xvfb.Name)!;
            var input = new X11InputInjector(display);
            var window = new X11TextWindow(xvfb.Name!, TimeSpan.Zero);

            input.Text("Grüße");
            Escape(input);

            Assert.Equal("Grüße", window.WaitForEnd().Text);
            input.Release();
        }
    }

    [Fact]
    public void Text_WithCapsLockOn_KeepsItsCase()
    {
        using var display = X11Display.Open(xvfb.Name)!;
        var input = new X11InputInjector(display);
        var window = new X11TextWindow(xvfb.Name!, TimeSpan.Zero);
        input.Key("CapsLock", down: true);
        input.Key("CapsLock", down: false);
        try
        {
            input.Text("Secret ä");
            input.Key("KeyA", down: true); // Caps Lock is on again afterwards
            input.Key("KeyA", down: false);
            Escape(input);

            Assert.Equal("Secret äA", window.WaitForEnd().Text);
        }
        finally
        {
            input.Key("CapsLock", down: true);
            input.Key("CapsLock", down: false);
            input.Release();
        }
    }

    [Fact]
    public void Text_RightAfterAKeyThatKeepsTheApplicationBusy_ArrivesCompletely()
    {
        using var display = X11Display.Open(xvfb.Name)!;
        var input = new X11InputInjector(display);
        var window = new X11TextWindow(xvfb.Name!, TimeSpan.Zero, afterFirstKey: TimeSpan.FromMilliseconds(400));

        input.Key("KeyA", down: true);
        input.Key("KeyA", down: false);
        input.Text("ä€");
        Escape(input);

        Assert.Equal("aä€", window.WaitForEnd().Text);
        input.Release();
    }

    [Fact]
    public async Task Text_WhileTheLayoutChanges_ArrivesCompletely()
    {
        // The new layout takes the characters off the keys between the two announcements.
        SetLayout("us");
        using var display = X11Display.Open(xvfb.Name)!;
        var input = new X11InputInjector(display);
        var window = new X11TextWindow(xvfb.Name!, TimeSpan.Zero);

        var typing = Task.Run(() => input.Text("中文"));
        while (!typing.IsCompleted && !IsOnAKey(0x01004E2D))
        {
            await Task.Delay(1);
        }

        SetLayout("us");
        await typing;
        Escape(input);

        Assert.Equal("中文", window.WaitForEnd().Text);
        input.Release();
    }

    /// <summary>Asks on a connection of its own, which has no old copy of the keymap.</summary>
    private bool IsOnAKey(nuint keysym)
    {
        using var display = X11Display.Open(xvfb.Name)!;
        lock (display.Gate)
        {
            return X11Native.XKeysymToKeycode(display.Handle, keysym) != 0;
        }
    }

    [Fact]
    public void Text_WithMoreForeignCharactersThanFreeKeys_ArrivesCompletely()
    {
        using var display = X11Display.Open(xvfb.Name)!;
        var input = new X11InputInjector(display);
        var window = new X11TextWindow(xvfb.Name!, TimeSpan.Zero);
        var text = string.Concat(Enumerable.Range(0x4E00, 300).Select(c => (char)c));

        input.Text(text);
        Escape(input);

        Assert.Equal(text, window.WaitForEnd().Text);
        input.Release();
    }

    [Fact]
    public void Buttons_ArriveAsMeant_WhenTheUserRenumberedThem()
    {
        using var display = X11Display.Open(xvfb.Name)!;
        var input = new X11InputInjector(display);
        var map = new byte[256];
        var count = X11Native.XGetPointerMapping(display.Handle, map, map.Length);
        var original = map[..count];
        byte[] changed = [3, 2, 1, 5, 4, .. original[5..]]; // left-handed, reversed wheel
        Assert.Equal(0, X11TextWindow.XSetPointerMapping(display.Handle, changed, count));
        try
        {
            var window = new X11TextWindow(xvfb.Name!, TimeSpan.Zero);
            input.MovePointer(100, 100);
            input.SetButton(PointerButtons.Left, down: true);
            input.SetButton(PointerButtons.Left, down: false);
            input.SetButton(PointerButtons.Right, down: true);
            input.SetButton(PointerButtons.Right, down: false);
            input.Wheel(0, 1);
            Escape(input);

            Assert.Equal([1u, 3u, 4u], window.WaitForEnd().Buttons);
        }
        finally
        {
            _ = X11TextWindow.XSetPointerMapping(display.Handle, original, count);
        }
    }

    [Fact]
    public void Release_LetsGoOfEverythingThatIsHeld()
    {
        // The X server keeps it pressed when the connection ends: the desktop the service leaves after a user switch.
        var display = xvfb.RequireDisplay();
        var input = new X11InputInjector(display);
        input.Key("ShiftLeft", down: true);
        input.SetButton(PointerButtons.Left, down: true);
        Assert.NotEqual(0u, Held(display));

        input.Release();

        Assert.Equal(0u, Held(display));
    }

    [Fact]
    public async Task Monitors_AreToldWhileAPictureIsTaken()
    {
        using var display = X11Display.Open(xvfb.Name)!;
        using var control = X11Display.Open(xvfb.Name)!;
        using var screen = new X11ScreenSource(display, control: control);
        using var taken = new ManualResetEventSlim();
        using var done = new ManualResetEventSlim();
        var capture = Task.Run(() =>
        {
            lock (display.Gate) // as during a capture and its encoding
            {
                taken.Set();
                done.Wait();
            }
        });
        taken.Wait();

        Assert.Single(await Task.Run(screen.GetMonitors).WaitAsync(TimeSpan.FromSeconds(10))); // every mouse event asks
        done.Set();
        await capture;
    }

    [Fact]
    public void UsersPrograms_InheritNothingOfTheService()
    {
        using var display = X11Display.Open(xvfb.Name)!;
        using var screen = new X11ScreenSource(display);
        var id = screen.GetMonitors()[0].Id;
        Assert.NotNull(screen.Capture(id, 60, CancellationToken.None));
        _ = screen.CaptureStream(id, "v1", VideoCodec.H264, 60, keyframe: true, CancellationToken.None);

        Permanent.InheritedDescriptors.KeepPrivate();
        Assert.Empty(Inherited()); // the service starts programs as the logged-on user
    }

    /// <summary>What a program started now gets besides its standard streams.</summary>
    private static HashSet<string> Inherited()
    {
        using var process = System.Diagnostics.Process.Start(
            new System.Diagnostics.ProcessStartInfo("/bin/ls", "-l /proc/self/fd") { RedirectStandardOutput = true })!;
        return process.StandardOutput.ReadToEnd().Split('\n')
            .Where(line => line.Contains(" -> ", StringComparison.Ordinal) && !line.Contains("/proc/", StringComparison.Ordinal))
            .Select(line => line.Split(" -> "))
            .Where(parts => int.Parse(parts[0].Split(' ')[^1], System.Globalization.CultureInfo.InvariantCulture) > 2)
            .Select(parts => parts[1])
            .ToHashSet(StringComparer.Ordinal);
    }

    private static uint Held(X11Display display)
    {
        lock (display.Gate)
        {
            _ = X11Native.XQueryPointer(display.Handle, display.Root, out _, out _, out _, out _, out _, out _, out var mask);
            return mask & (0x1 | 0x100); // Shift, button 1
        }
    }

    private static void Escape(X11InputInjector input)
    {
        input.Key("Escape", down: true);
        input.Key("Escape", down: false);
    }

    private void SetLayout(string layout)
    {
        using var process = System.Diagnostics.Process.Start("setxkbmap", $"-display {xvfb.Name} {layout}");
        process.WaitForExit();
        Assert.Equal(0, process.ExitCode);
    }

    [Fact]
    public void Buttons_Keys_TextAndSpecialKeys_CauseNoXErrors()
    {
        var input = new X11InputInjector(xvfb.RequireDisplay());
        var errors = X11Display.Errors;

        input.SetButton(PointerButtons.Left, down: true);
        input.SetButton(PointerButtons.Left, down: false);
        input.Wheel(1, -2);
        input.Key("ShiftLeft", down: true);
        input.Key("KeyA", down: true);
        input.Key("KeyA", down: false);
        input.Key("ShiftLeft", down: false);
        input.Key("NoSuchKey", down: true);
        input.Text("Grüße €\n");
        input.Special(SpecialKeyKind.AltTab);

        Assert.Equal(errors, X11Display.Errors);
    }

    [Theory]
    [InlineData("KeyA", 30)]
    [InlineData("Digit1", 2)]
    [InlineData("IntlRo", 89)]
    [InlineData("IntlYen", 124)]
    [InlineData("ArrowUp", 103)]
    [InlineData("MetaLeft", 125)]
    [InlineData("NumpadEnter", 96)]
    public void KeyCodes_MapToEvdev(string code, int evdev) => Assert.Equal(evdev, KeyCodes.FromCode(code));

    [Theory]
    [InlineData("a", 0x61)]
    [InlineData("ü", 0xFC)]
    [InlineData("€", 0x010020AC)]
    [InlineData("\n", 0xFF0D)]
    public void KeysymFor_UsesLatin1AndUnicodeRanges(string text, long keysym) =>
        Assert.Equal((nuint)keysym, X11InputInjector.KeysymFor(text.EnumerateRunes().First()));
}
