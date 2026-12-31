// SPDX-License-Identifier: AGPL-3.0-only
// Copyright (C) MK-ITSolutions and contributors

using System.Collections.Concurrent;
using System.Runtime.InteropServices;
using MKITS.SupportSuite.Agent.Core.Features;
using MKITS.SupportSuite.Agent.Windows.Elevation;
using MKITS.SupportSuite.Agent.Windows.Native;
using MKITS.SupportSuite.Agent.Windows.Platform;

namespace MKITS.SupportSuite.Agent.Windows.Tests;

/// <summary>Runs alone: there is only one pointer and one active window.</summary>
[CollectionDefinition(Name, DisableParallelization = true)]
public sealed class RealInputGroup
{
    public const string Name = "Real input";
}

/// <summary>Input as the injector sends it, and on the real desktop of the test machine.</summary>
[Collection(RealInputGroup.Name)]
public sealed class SendInputInjectorTests
{
    private static readonly TimeSpan Limit = TimeSpan.FromSeconds(20);

    [Fact]
    public async Task KeyReleasedWhileWindowsRefusesInput_IsReleasedAsSoonAsItAcceptsAgain()
    {
        var sent = new ConcurrentQueue<(ushort Scan, bool Up)>();
        var refuse = false;
        var injector = new SendInputInjector(
            inputs =>
            {
                if (Volatile.Read(ref refuse))
                {
                    return false;
                }

                foreach (var input in inputs)
                {
                    sent.Enqueue((input.Data.Keyboard.ScanCode, (input.Data.Keyboard.Flags & NativeMethods.KeyEventKeyUp) != 0));
                }

                return true;
            },
            () => false,
            TimeSpan.FromMilliseconds(20));
        injector.Key("ControlLeft", down: true);

        Volatile.Write(ref refuse, true); // a UAC prompt appears
        injector.Key("KeyA", down: true); // never arrived, so there is nothing to release later
        injector.Key("KeyA", down: false);
        injector.Key("ControlLeft", down: false);
        await Task.Delay(100);
        Assert.Single(sent);

        Volatile.Write(ref refuse, false); // the supporter does nothing more
        for (var i = 0; i < 500 && sent.Count < 2; i++)
        {
            await Task.Delay(20);
        }

        Assert.Equal([((ushort)0x1D, false), ((ushort)0x1D, true)], sent);
    }

    [Fact]
    public void SwappedMouseButtons_AreSwappedBack_AndReleasedAsPressed()
    {
        var sent = new List<uint>();
        var swapped = true;
        var injector = new SendInputInjector(
            inputs =>
            {
                sent.AddRange(inputs.Select(i => i.Data.Mouse.Flags));
                return true;
            },
            () => swapped);

        injector.SetButton(PointerButtons.Left, down: true);
        swapped = false;
        injector.SetButton(PointerButtons.Left, down: false);
        injector.SetButton(PointerButtons.Left, down: true);
        injector.ReleaseAll();

        Assert.Equal(
            [NativeMethods.MouseEventRightDown, NativeMethods.MouseEventRightUp, NativeMethods.MouseEventLeftDown, NativeMethods.MouseEventLeftUp],
            sent);
    }

    [Fact]
    public void WindowRights_OwnProcessIsAtLeastMedium_AndAnUnknownOneIsNotTold()
    {
        Assert.InRange(WindowRights.LevelOf((uint)Environment.ProcessId) ?? 0, 0x2000u, 0x4000u);
        Assert.Null(WindowRights.LevelOf(3)); // process ids are multiples of four
        Assert.False(WindowRights.RefusesInput(atPointer: true));
    }

    [Fact]
    public void MovePointer_ReachesExactlyThePixel()
    {
        var bounds = SystemInformation.VirtualScreen;
        var injector = new SendInputInjector();
        var wrong = new List<string>();

        for (var i = 0; i < 400; i++)
        {
            var x = bounds.Left + (i * 7 % bounds.Width);
            var y = bounds.Top + (i * 3 % bounds.Height);
            injector.MovePointer(x, y);
            if (NativeMethods.GetCursorPos(out var actual) && (actual.X != x || actual.Y != y))
            {
                wrong.Add($"{x},{y} -> {actual.X},{actual.Y}");
            }
        }

        Assert.True(wrong.Count == 0, $"{wrong.Count} of 400 on {bounds}: {string.Join("; ", wrong.Take(8))}");
    }

    [Fact]
    public async Task OtherDesktop_WindowsReportsTheRefusal()
    {
        // As with a UAC prompt or the lock screen: this thread's desktop is not the one that receives input.
        var other = DesktopThreadTests.CreateTestDesktop();
        using var thread = new DesktopThread();
        var accepted = await thread.InvokeAsync(() =>
        {
            Assert.True(thread.SwitchTo(other));
            var results = new List<bool>();
            var injector = new SendInputInjector(
                inputs =>
                {
                    var sent = NativeMethods.SendInput((uint)inputs.Length, inputs, Marshal.SizeOf<NativeMethods.Input>());
                    results.Add(sent != 0);
                    return sent != 0;
                },
                () => false);
            injector.Key("F24", down: true);
            return results;
        }).WaitAsync(Limit);

        Assert.Equal([false], accepted);
    }

    [Fact]
    public async Task Text_ArrivesCompletely()
    {
        var text = string.Concat(Enumerable.Range(0, 340).Select(i => $"Zeile {i:000} äß€\n")).PadRight(4096, 'x')[..4096];
        await using var window = await InputWindow.OpenAsync();

        new SendInputInjector().Text(text);

        var typed = await window.WaitForTextAsync(text.Length);
        Assert.Equal(text, typed);
    }

    [Theory]
    [InlineData("NumLock", Keys.NumLock)]
    [InlineData("Pause", Keys.Pause)]
    [InlineData("ArrowLeft", Keys.Left)]
    [InlineData("Numpad4", Keys.Left, Keys.NumPad4)]
    [InlineData("AltRight", Keys.Menu)]
    [InlineData("NumpadEnter", Keys.Enter)]
    public async Task Key_ArrivesAsTheRightOne(string code, params Keys[] expected)
    {
        await using var window = await InputWindow.OpenAsync();
        var injector = new SendInputInjector();

        injector.Key(code, down: true);
        injector.Key(code, down: false);

        Assert.Contains(await window.WaitForKeyAsync(), expected);
    }

    [Fact]
    public void EveryKey_IsKnownToWindows()
    {
        // Keys of Japanese and Brazilian keyboards do not exist on other layouts.
        string[] foreign = ["IntlRo", "IntlYen", "KanaMode", "Convert", "NonConvert", "NumpadComma"];

        var unknown = ScanCodes.KnownCodes.Where(c => MapVirtualKey(ScanCodes.FromCode(c)!.Value, ScanCodeToVirtualKey) == 0);

        Assert.Empty(unknown.Except(foreign));
    }

    [Fact]
    public async Task Buttons_ArriveAsMeant_AlsoWhenTheUserSwappedThem()
    {
        await using var window = await InputWindow.OpenAsync();
        var injector = new SendInputInjector();
        injector.SetButton(PointerButtons.Left, down: true);
        injector.SetButton(PointerButtons.Left, down: false);
        Assert.Equal(MouseButtons.Left, await window.WaitForClickAsync());

        _ = SwapMouseButton(true);
        try
        {
            injector.SetButton(PointerButtons.Left, down: true);
            injector.SetButton(PointerButtons.Left, down: false);
            Assert.Equal(MouseButtons.Left, await window.WaitForClickAsync());
        }
        finally
        {
            _ = SwapMouseButton(false);
        }
    }

    private const uint ScanCodeToVirtualKey = 3; // MAPVK_VSC_TO_VK_EX

    [DllImport("user32.dll", EntryPoint = "MapVirtualKeyW")]
    [DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
    private static extern uint MapVirtualKey(uint code, uint type);

    [DllImport("user32.dll")]
    [DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool SwapMouseButton(bool swap);
}
