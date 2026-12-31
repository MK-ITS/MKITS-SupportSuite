// SPDX-License-Identifier: AGPL-3.0-only
// Copyright (C) MK-ITSolutions and contributors

using System.Runtime.InteropServices;
using MKITS.SupportSuite.Agent.Core.Features;
using MKITS.SupportSuite.Agent.Windows.Native;
using MKITS.SupportSuite.Common.Protocol.V0;
using static MKITS.SupportSuite.Agent.Windows.Native.NativeMethods;

namespace MKITS.SupportSuite.Agent.Windows.Platform;

/// <summary>
/// Injects input with <c>SendInput</c>: absolute coordinates on the virtual desktop, physical keys as scan codes
/// (the customer's layout produces the character), text as Unicode. Input into elevated windows and the secure
/// desktop is blocked by Windows (UIPI) unless the client runs elevated / as the service helper (Phase 8.4).
/// A release that Windows refuses – a UAC prompt or the lock screen appeared while a key was held – is made up for as
/// soon as it accepts input again; otherwise the key would stay pressed for the customer.
/// </summary>
public sealed class SendInputInjector : IInputInjector
{
    private const ushort EnterScanCode = 0x1C; // ScanCodes: "Enter"
    private const ushort TabScanCode = 0x0F;   // ScanCodes: "Tab"
    private static readonly int InputSize = Marshal.SizeOf<NativeMethods.Input>();
    private static readonly TimeSpan RetryInterval = TimeSpan.FromMilliseconds(500);

    private readonly Func<NativeMethods.Input[], bool> _send;
    private readonly Func<bool> _buttonsSwapped;
    private readonly TimeSpan _retryInterval;
    private readonly Lock _gate = new();

    /// <summary>What is held, with the input that releases it. Keys by scan code, buttons by their negative value.</summary>
    private readonly Dictionary<int, NativeMethods.Input> _held = [];

    /// <summary>Releases Windows refused.</summary>
    private readonly Dictionary<int, NativeMethods.Input> _owed = [];
    private bool _retrying;

    public SendInputInjector()
        : this(static inputs => SendInput((uint)inputs.Length, inputs, InputSize) != 0, static () => GetSystemMetrics(SmSwapButton) != 0)
    {
    }

    /// <summary>For tests: how input is sent (<c>false</c> if Windows refuses) and whether the mouse buttons are swapped.</summary>
    internal SendInputInjector(Func<NativeMethods.Input[], bool> send, Func<bool> buttonsSwapped, TimeSpan? retryInterval = null)
    {
        _send = send;
        _buttonsSwapped = buttonsSwapped;
        _retryInterval = retryInterval ?? RetryInterval;
    }

    public void MovePointer(int x, int y)
    {
        var left = GetSystemMetrics(SmXVirtualScreen);
        var top = GetSystemMetrics(SmYVirtualScreen);
        Send([Mouse(
            Absolute(x - left, GetSystemMetrics(SmCxVirtualScreen)),
            Absolute(y - top, GetSystemMetrics(SmCyVirtualScreen)),
            0,
            MouseEventMove | MouseEventAbsolute | MouseEventVirtualDesk)]);
    }

    /// <summary>
    /// A pixel in the units of <c>SendInput</c> (65536 for the whole width). Windows rounds down when it converts back, so
    /// this rounds up; otherwise the pointer often ends up one pixel to the left or above.
    /// </summary>
    internal static int Absolute(int pixel, int size) =>
        size <= 0 ? 0 : (int)Math.Clamp(((pixel * 65536L) + size - 1) / size, 0, 65535);

    public void SetButton(PointerButtons button, bool down)
    {
        // On a computer for left-handed users Windows swaps injected buttons as well: the supporter's left click opened the
        // context menu. A button is released as it was pressed, even if the setting changes in between.
        var physical = button switch
        {
            PointerButtons.Left when down && _buttonsSwapped() => PointerButtons.Right,
            PointerButtons.Right when down && _buttonsSwapped() => PointerButtons.Left,
            _ => button,
        };
        var (press, release, data) = physical switch
        {
            PointerButtons.Left => (MouseEventLeftDown, MouseEventLeftUp, 0u),
            PointerButtons.Right => (MouseEventRightDown, MouseEventRightUp, 0u),
            PointerButtons.Middle => (MouseEventMiddleDown, MouseEventMiddleUp, 0u),
            PointerButtons.Back => (MouseEventXDown, MouseEventXUp, XButton1),
            PointerButtons.Forward => (MouseEventXDown, MouseEventXUp, XButton2),
            _ => (0u, 0u, 0u),
        };

        if (press == 0)
        {
            return;
        }

        if (down)
        {
            Press(-(int)button, Mouse(0, 0, data, press), Mouse(0, 0, data, release));
        }
        else
        {
            Release(-(int)button, Mouse(0, 0, data, release));
        }
    }

    public void Wheel(int deltaX, int deltaY)
    {
        if (deltaY != 0)
        {
            Send([Mouse(0, 0, unchecked((uint)(deltaY * WheelDelta)), MouseEventWheel)]);
        }

        if (deltaX != 0)
        {
            Send([Mouse(0, 0, unchecked((uint)(deltaX * WheelDelta)), MouseEventHWheel)]);
        }
    }

    public void Key(string code, bool down)
    {
        if (ScanCodes.FromCode(code) is not { } scanCode)
        {
            return;
        }

        var (press, release) = scanCode == ScanCodes.Pause
            ? (VirtualKey(VkPause, 0), VirtualKey(VkPause, KeyEventKeyUp)) // SendInput knows no E1 sequences
            : (Keyboard((ushort)(scanCode & 0xFF), Flags(scanCode)), Keyboard((ushort)(scanCode & 0xFF), Flags(scanCode) | KeyEventKeyUp));
        if (down)
        {
            Press(scanCode, press, release);
        }
        else
        {
            Release(scanCode, release);
        }
    }

    public void Text(string text)
    {
        ArgumentNullException.ThrowIfNull(text);

        var inputs = new List<NativeMethods.Input>(text.Length * 2);
        foreach (var unit in text)
        {
            // Line breaks and tabs as the keys (as on Linux): as Unicode characters many programs ignore them.
            if (unit is '\n' or '\t')
            {
                var scanCode = unit == '\n' ? EnterScanCode : TabScanCode;
                inputs.Add(Keyboard(scanCode, KeyEventScanCode));
                inputs.Add(Keyboard(scanCode, KeyEventScanCode | KeyEventKeyUp));
                continue;
            }

            if (unit == '\r')
            {
                continue;
            }

            inputs.Add(Keyboard(unit, KeyEventUnicode));
            inputs.Add(Keyboard(unit, KeyEventUnicode | KeyEventKeyUp));
        }

        Send([.. inputs]);
    }

    public void Special(SpecialKeyKind kind)
    {
        switch (kind)
        {
            case SpecialKeyKind.Win:
                Chord("MetaLeft");
                break;
            case SpecialKeyKind.AltTab:
                Chord("AltLeft", "Tab");
                break;
            case SpecialKeyKind.PrintScreen:
                Chord("PrintScreen");
                break;
            default:
                // Ctrl+Alt+Del (secure attention sequence) can only be raised by the service via SendSAS (Phase 8.4).
                break;
        }
    }

    public bool IsRefused(bool atPointer) => WindowRights.RefusesInput(atPointer);

    /// <summary>Releases everything that is still held: the program that asked for it is gone.</summary>
    internal void ReleaseAll()
    {
        lock (_gate)
        {
            foreach (var (id, release) in _held.ToList())
            {
                Release(id, release);
            }
        }
    }

    private void Press(int id, NativeMethods.Input press, NativeMethods.Input release)
    {
        lock (_gate)
        {
            if (Send([press]))
            {
                _held[id] = release;
            }
        }
    }

    private void Release(int id, NativeMethods.Input release)
    {
        lock (_gate)
        {
            var held = _held.Remove(id, out var matching);
            if (Send([held ? matching : release]) || !held)
            {
                return;
            }

            _owed[id] = matching;
            if (!_retrying)
            {
                _retrying = true;
                _ = RetryAsync();
            }
        }
    }

    /// <summary>Tries the refused releases again until Windows accepts them, also when no further input arrives.</summary>
    private async Task RetryAsync()
    {
        while (true)
        {
            await Task.Delay(_retryInterval).ConfigureAwait(false);
            lock (_gate)
            {
                if (ReleaseOwed())
                {
                    _retrying = false;
                    return;
                }
            }
        }
    }

    /// <summary><c>true</c> once nothing is owed any more (caller holds the lock).</summary>
    private bool ReleaseOwed()
    {
        foreach (var (id, release) in _owed.ToList())
        {
            if (!_send([release]))
            {
                return false;
            }

            _owed.Remove(id);
        }

        return true;
    }

    private void Chord(params string[] codes)
    {
        foreach (var code in codes)
        {
            Key(code, down: true);
        }

        for (var i = codes.Length - 1; i >= 0; i--)
        {
            Key(codes[i], down: false);
        }
    }

    private static uint Flags(ushort scanCode) => KeyEventScanCode | (ScanCodes.IsExtended(scanCode) ? KeyEventExtendedKey : 0);

    private static NativeMethods.Input VirtualKey(ushort key, uint flags) => new()
    {
        Type = InputKeyboard,
        Data = new InputUnion { Keyboard = new KeyboardInput { VirtualKey = key, Flags = flags } },
    };

    private static NativeMethods.Input Keyboard(ushort scanCode, uint flags) => new()
    {
        Type = InputKeyboard,
        Data = new InputUnion { Keyboard = new KeyboardInput { ScanCode = scanCode, Flags = flags } },
    };

    private static NativeMethods.Input Mouse(int x, int y, uint data, uint flags) =>
        new() { Type = InputMouse, Data = new InputUnion { Mouse = new MouseInput { X = x, Y = y, MouseData = data, Flags = flags } } };

    /// <summary><c>false</c> if Windows refused. Owed releases go first: a held Ctrl would turn the next key into a shortcut.</summary>
    private bool Send(NativeMethods.Input[] inputs)
    {
        if (inputs.Length == 0)
        {
            return true;
        }

        lock (_gate)
        {
            return ReleaseOwed() && _send(inputs);
        }
    }
}
