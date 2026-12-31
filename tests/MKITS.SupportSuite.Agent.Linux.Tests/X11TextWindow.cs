// SPDX-License-Identifier: AGPL-3.0-only
// Copyright (C) MK-ITSolutions and contributors

using System.Globalization;
using System.Runtime.InteropServices;
using System.Text;

namespace MKITS.SupportSuite.Agent.Linux.Tests;

/// <summary>
/// An application on the X server: a window with the keyboard focus on a connection of its own, which looks up what each
/// key press means when it gets to it – after <c>delay</c>, as a busy program does. Escape ends it.
/// </summary>
internal sealed partial class X11TextWindow
{
    private const string LibX11 = "libX11.so.6";
    private const int KeyPress = 2;
    private const int ButtonPress = 4;
    private const int MapNotify = 19;
    private const int MappingNotify = 34;
    private const nuint Escape = 0xFF1B;

    private readonly Thread _thread;
    private readonly TaskCompletionSource _ready = new(TaskCreationOptions.RunContinuationsAsynchronously);
    private readonly StringBuilder _text = new();
    private readonly List<uint> _buttons = [];

    public X11TextWindow(string display, TimeSpan delay)
    {
        _thread = new Thread(() => Run(display, delay)) { IsBackground = true };
        _thread.Start();
        Assert.True(_ready.Task.Wait(TimeSpan.FromSeconds(20)), "the window did not appear");
    }

    /// <summary>What happened when (milliseconds), for a failed test.</summary>
    public StringBuilder Trace { get; } = new();

    /// <summary>What arrived until Escape.</summary>
    public (string Text, IReadOnlyList<uint> Buttons) WaitForEnd()
    {
        Assert.True(_thread.Join(TimeSpan.FromSeconds(60)), "Escape did not arrive");
        return (_text.ToString(), _buttons);
    }

    private unsafe void Run(string name, TimeSpan delay)
    {
        var display = XOpenDisplay(name);
        var window = XCreateSimpleWindow(display, XDefaultRootWindow(display), 0, 0, 400, 300, 0, 0, 0);
        _ = XSelectInput(display, window, 0x1 | 0x4 | 0x20000); // KeyPress, ButtonPress, StructureNotify
        _ = XMapWindow(display, window);
        var xevent = stackalloc long[32];
        do
        {
            _ = XNextEvent(display, xevent);
        }
        while (*(int*)xevent != MapNotify);

        _ = XSetInputFocus(display, window, 2, 0);
        _ = XSync(display, 0);
        _ready.SetResult();
        var buffer = stackalloc byte[64];
        while (true)
        {
            _ = XNextEvent(display, xevent);
            switch (*(int*)xevent)
            {
                case MappingNotify:
                    var before = System.Diagnostics.Stopwatch.GetTimestamp();
                    _ = XRefreshKeyboardMapping(xevent);
                    Trace.Append(CultureInfo.InvariantCulture, $"{Environment.TickCount64 % 100000} M{*((int*)xevent + 11)} {System.Diagnostics.Stopwatch.GetElapsedTime(before).TotalMilliseconds:F0}ms q{XQLength(display)}; ");
                    break;
                case ButtonPress:
                    _buttons.Add(*(uint*)((byte*)xevent + 84)); // XButtonEvent.button
                    break;
                case KeyPress:
                    Thread.Sleep(delay);
                    nuint keysym = 0;
                    _ = XLookupString(xevent, buffer, 64, &keysym, 0);
                    Trace.Append(CultureInfo.InvariantCulture, $"{Environment.TickCount64 % 100000} K{*(uint*)((byte*)xevent + 84)}={keysym:x} q{XQLength(display)}; ");
                    if (keysym == Escape)
                    {
                        _ = XCloseDisplay(display);
                        return;
                    }

                    Append(keysym);
                    break;
                default:
                    break;
            }
        }
    }

    private void Append(nuint keysym)
    {
        switch (keysym)
        {
            case 0xFF0D:
                _text.Append('\n');
                break;
            case 0xFF09:
                _text.Append('\t');
                break;
            case (>= 0xFFE0 and <= 0xFFEF) or (>= 0xFE00 and <= 0xFE0F):
                break; // Shift, Caps Lock, AltGr
            case < 256:
                _text.Append((char)keysym);
                break;
            case >= 0x01000000 and <= 0x0110FFFF:
                _text.Append(new Rune((uint)keysym - 0x01000000).ToString());
                break;
            default:
                _text.Append(CultureInfo.InvariantCulture, $"<{keysym:x}>");
                break;
        }
    }

    [LibraryImport(LibX11, StringMarshalling = StringMarshalling.Utf8)]
    private static partial nint XOpenDisplay(string name);

    [LibraryImport(LibX11)]
    private static partial int XQLength(nint display);

    [LibraryImport(LibX11)]
    private static partial int XCloseDisplay(nint display);

    [LibraryImport(LibX11)]
    private static partial nuint XDefaultRootWindow(nint display);

    [LibraryImport(LibX11)]
    private static partial nuint XCreateSimpleWindow(nint display, nuint parent, int x, int y, uint width, uint height, uint borderWidth, nuint border, nuint background);

    [LibraryImport(LibX11)]
    private static partial int XSelectInput(nint display, nuint window, nint mask);

    [LibraryImport(LibX11)]
    private static partial int XMapWindow(nint display, nuint window);

    [LibraryImport(LibX11)]
    private static partial int XSetInputFocus(nint display, nuint focus, int revertTo, nuint time);

    [LibraryImport(LibX11)]
    private static partial int XSync(nint display, int discard);

    [LibraryImport(LibX11)]
    private static unsafe partial int XNextEvent(nint display, long* xevent);

    [LibraryImport(LibX11)]
    private static unsafe partial int XRefreshKeyboardMapping(long* xevent);

    [LibraryImport(LibX11)]
    private static unsafe partial int XLookupString(long* xevent, byte* buffer, int length, nuint* keysym, nint status);

    [LibraryImport(LibX11)]
    internal static partial int XSetPointerMapping(nint display, byte[] map, int length);
}
