// SPDX-License-Identifier: AGPL-3.0-only
// Copyright (C) MK-ITSolutions and contributors

using System.Globalization;
using System.Runtime.InteropServices;
using System.Text;

namespace MKITS.SupportSuite.Agent.Linux.Tests;

/// <summary>
/// An application on the X server: a window with the keyboard focus on a connection of its own, which looks up what each
/// key press means when it gets to it – after <c>delay</c>, as a busy program does. Its first key may keep it busy for
/// <c>afterFirstKey</c>. Escape ends it.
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

    public X11TextWindow(string display, TimeSpan delay, TimeSpan afterFirstKey = default)
    {
        _thread = new Thread(() => Run(display, delay, afterFirstKey)) { IsBackground = true };
        _thread.Start();
        Assert.True(_ready.Task.Wait(TimeSpan.FromSeconds(20)), "the window did not appear");
    }

    /// <summary>What arrived until Escape.</summary>
    public (string Text, IReadOnlyList<uint> Buttons) WaitForEnd()
    {
        Assert.True(_thread.Join(TimeSpan.FromSeconds(60)), "Escape did not arrive");
        return (_text.ToString(), _buttons);
    }

    private unsafe void Run(string name, TimeSpan delay, TimeSpan afterFirstKey)
    {
        WarmUp(name);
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
                    _ = XRefreshKeyboardMapping(xevent);
                    break;
                case ButtonPress:
                    _buttons.Add(*(uint*)((byte*)xevent + 84)); // XButtonEvent.button
                    break;
                case KeyPress:
                    if (delay > TimeSpan.Zero)
                    {
                        Thread.Sleep(delay); // not Sleep(0): on a busy machine that waits for all others, with every key
                    }

                    nuint keysym = 0;
                    _ = XLookupString(xevent, buffer, 64, &keysym, 0);
                    if (keysym == Escape)
                    {
                        _ = XCloseDisplay(display);
                        return;
                    }

                    Append(_text, keysym);
                    if (afterFirstKey > TimeSpan.Zero)
                    {
                        Thread.Sleep(afterFirstKey);
                        afterFirstKey = TimeSpan.Zero;
                    }

                    break;
                default:
                    break;
            }
        }
    }

    /// <summary>
    /// Everything that handles a key runs once, on another connection. .NET compiles code when it is first used; on a busy
    /// machine that took this window longer than any real application takes for a key.
    /// </summary>
    private static unsafe void WarmUp(string name)
    {
        var display = XOpenDisplay(name);
        var xevent = stackalloc long[32];
        new Span<long>(xevent, 32).Clear();
        *(int*)xevent = KeyPress;
        xevent[3] = display;
        *(uint*)((byte*)xevent + 84) = 38; // XKeyEvent.keycode
        var buffer = stackalloc byte[64];
        nuint keysym = 0;
        _ = XLookupString(xevent, buffer, 64, &keysym, 0);
        var text = new StringBuilder();
        Append(text, keysym);
        Append(text, 0x010020AC);
        *(int*)xevent = MappingNotify;
        *((int*)xevent + 11) = 1; // XMappingEvent.request: MappingKeyboard
        _ = XRefreshKeyboardMapping(xevent);
        _ = XCloseDisplay(display);
    }

    private static void Append(StringBuilder text, nuint keysym)
    {
        switch (keysym)
        {
            case 0xFF0D:
                text.Append('\n');
                break;
            case 0xFF09:
                text.Append('\t');
                break;
            case (>= 0xFFE0 and <= 0xFFEF) or (>= 0xFE00 and <= 0xFE0F):
                break; // Shift, Caps Lock, AltGr
            case < 256:
                text.Append((char)keysym);
                break;
            case >= 0x01000000 and <= 0x0110FFFF:
                text.Append(new Rune((uint)keysym - 0x01000000).ToString());
                break;
            default:
                text.Append(CultureInfo.InvariantCulture, $"<{keysym:x}>");
                break;
        }
    }

    [LibraryImport(LibX11, StringMarshalling = StringMarshalling.Utf8)]
    private static partial nint XOpenDisplay(string name);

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
