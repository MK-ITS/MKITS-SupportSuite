// SPDX-License-Identifier: AGPL-3.0-only
// Copyright (C) MK-ITSolutions and contributors

using MKITS.SupportSuite.Agent.Core.Features;
using MKITS.SupportSuite.Agent.Linux.Native;
using MKITS.SupportSuite.Common.Protocol.V0;

namespace MKITS.SupportSuite.Agent.Linux.Platform;

/// <summary>
/// Input on X11 through the XTest extension. Keys are injected by physical position (evdev key code + 8, the keycode
/// numbering of current X servers), so the result depends on the keyboard layout of this computer – like a local key
/// press. Text mode does not depend on the layout (<see cref="X11TextTyper"/>).
/// </summary>
internal sealed class X11InputInjector(X11Display display) : IInputInjector
{
    /// <summary>X keycodes are evdev codes plus 8 (xkeyboard-config "evdev" keycodes).</summary>
    internal const int EvdevOffset = 8;

    private readonly X11TextTyper _typer = new(display);

    /// <summary>Held keycodes and buttons: the X server keeps them pressed even when this connection is closed.</summary>
    private readonly HashSet<uint> _heldKeys = [];
    private readonly Dictionary<PointerButtons, uint> _heldButtons = [];

    public void MovePointer(int x, int y)
    {
        lock (display.Gate)
        {
            if (display.IsBroken)
            {
                return; // the X server is gone (see X11Display.IsBroken)
            }

            _ = X11Native.XTestFakeMotionEvent(display.Handle, -1, x, y, 0);
            _ = X11Native.XFlush(display.Handle);
        }
    }

    public void SetButton(PointerButtons button, bool down)
    {
        var x11Button = button switch
        {
            PointerButtons.Left => 1u,
            PointerButtons.Middle => 2u,
            PointerButtons.Right => 3u,
            PointerButtons.Back => 8u,
            PointerButtons.Forward => 9u,
            _ => 0u,
        };
        if (x11Button == 0)
        {
            return;
        }

        lock (display.Gate)
        {
            if (display.IsBroken)
            {
                return; // the X server is gone (see X11Display.IsBroken)
            }

            // Released as it was pressed, even if the user swaps the buttons in between.
            if (!down && _heldButtons.Remove(button, out var pressed))
            {
                x11Button = pressed;
            }
            else
            {
                x11Button = Physical(x11Button);
            }

            if (down)
            {
                _heldButtons[button] = x11Button;
            }

            _ = X11Native.XTestFakeButtonEvent(display.Handle, x11Button, down, 0);
            _ = X11Native.XFlush(display.Handle);
        }
    }

    /// <summary>One click of button 4/5 (vertical) or 6/7 (horizontal) per notch; positive <paramref name="deltaY"/> scrolls up.</summary>
    public void Wheel(int deltaX, int deltaY)
    {
        lock (display.Gate)
        {
            if (display.IsBroken)
            {
                return; // the X server is gone (see X11Display.IsBroken)
            }

            Click(deltaY > 0 ? 4u : 5u, Math.Abs(deltaY));
            Click(deltaX > 0 ? 7u : 6u, Math.Abs(deltaX));
            _ = X11Native.XFlush(display.Handle);
        }
    }

    /// <summary>The X server auto-repeats a key held with XTest.</summary>
    public bool RepeatsHeldKeys => true;

    public void Key(string code, bool down)
    {
        if (KeyCodes.FromCode(code) is not { } evdev)
        {
            return;
        }

        lock (display.Gate)
        {
            if (display.IsBroken)
            {
                return; // the X server is gone (see X11Display.IsBroken)
            }

            var keycode = (uint)(evdev + EvdevOffset);
            _ = down ? _heldKeys.Add(keycode) : _heldKeys.Remove(keycode);
            _ = X11Native.XTestFakeKeyEvent(display.Handle, keycode, down, 0);
            _ = X11Native.XFlush(display.Handle);
            if (down)
            {
                _typer.NoteKeyPress();
            }
        }
    }

    public void Text(string text)
    {
        ArgumentNullException.ThrowIfNull(text);
        _typer.Type(text);
    }

    /// <summary>
    /// Leaves the X server as it was: releases what is still held and takes typed characters off the keys. For a desktop
    /// that stays while this connection ends (the service moves on to another user's desktop).
    /// </summary>
    public void Release()
    {
        lock (display.Gate)
        {
            if (display.IsBroken)
            {
                return;
            }

            foreach (var keycode in _heldKeys)
            {
                _ = X11Native.XTestFakeKeyEvent(display.Handle, keycode, false, 0);
            }

            foreach (var button in _heldButtons.Values)
            {
                _ = X11Native.XTestFakeButtonEvent(display.Handle, button, false, 0);
            }

            _heldKeys.Clear();
            _heldButtons.Clear();
            _typer.GiveBack();
        }
    }

    public void Special(SpecialKeyKind kind)
    {
        string[] chord = kind switch
        {
            SpecialKeyKind.Win => ["MetaLeft"],
            SpecialKeyKind.AltTab => ["AltLeft", "Tab"],
            SpecialKeyKind.PrintScreen => ["PrintScreen"],
            SpecialKeyKind.CtrlAltDel => ["ControlLeft", "AltLeft", "Delete"], // desktop-specific action (often log-out dialog)
            _ => [],
        };

        foreach (var code in chord)
        {
            Key(code, down: true);
        }

        foreach (var code in Enumerable.Reverse(chord))
        {
            Key(code, down: false);
        }
    }

    /// <summary>Latin-1 characters are their own keysyms; everything else uses the Unicode keysym range.</summary>
    internal static nuint KeysymFor(System.Text.Rune rune) => rune.Value switch
    {
        '\n' or '\r' => 0xFF0D, // Return
        '\t' => 0xFF09,         // Tab
        '\b' => 0xFF08,         // BackSpace
        >= 0x20 and <= 0x7E or >= 0xA0 and <= 0xFF => (nuint)rune.Value,
        _ => (nuint)(0x01000000 | rune.Value),
    };

    private void Click(uint button, int count)
    {
        if (count == 0)
        {
            return;
        }

        button = Physical(button);
        for (var i = 0; i < Math.Min(count, 10); i++)
        {
            _ = X11Native.XTestFakeButtonEvent(display.Handle, button, true, 0);
            _ = X11Native.XTestFakeButtonEvent(display.Handle, button, false, 0);
        }
    }

    /// <summary>
    /// The button to press so that <paramref name="button"/> arrives: the user may have renumbered them (left-handed with
    /// <c>xmodmap -e "pointer = 3 2 1"</c>, reversed wheel), and the X server applies that to injected ones, too.
    /// </summary>
    private uint Physical(uint button)
    {
        var map = new byte[256];
        var count = X11Native.XGetPointerMapping(display.Handle, map, map.Length);
        var index = Array.IndexOf(map, (byte)button, 0, Math.Clamp(count, 0, map.Length));
        return index >= 0 ? (uint)(index + 1) : button;
    }
}
