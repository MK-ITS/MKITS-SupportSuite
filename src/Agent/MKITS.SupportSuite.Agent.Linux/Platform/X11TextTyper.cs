// SPDX-License-Identifier: AGPL-3.0-only
// Copyright (C) MK-ITSolutions and contributors

using System.Diagnostics;
using System.Runtime.InteropServices;
using MKITS.SupportSuite.Agent.Linux.Native;

namespace MKITS.SupportSuite.Agent.Linux.Platform;

/// <summary>
/// Types text on X11, whatever the keyboard layout. A character of the active layout is typed with its own key (and Shift
/// or AltGr). All others are put onto keys that have no character, and stay there: an application learns what a key
/// means only when it gets to the key press, and then asks the X server for the <b>current</b> keymap. An earlier version
/// used one spare key and gave it back after each character – almost nothing arrived.
/// </summary>
internal sealed class X11TextTyper(X11Display display)
{
    private const nuint ShiftKeysym = 0xFFE1;     // Shift_L
    private const nuint AltGrKeysym = 0xFE03;     // ISO_Level3_Shift
    private const nuint CapsLockKeysym = 0xFFE5;  // Caps_Lock
    private const uint ShiftMask = 1;
    private const uint LockMask = 2;

    /// <summary>How long applications get to look up what was typed before the keymap changes: this and so much per character.</summary>
    private static readonly TimeSpan SettlingTime = TimeSpan.FromMilliseconds(200);
    private static readonly TimeSpan SettlingTimePerCharacter = TimeSpan.FromMilliseconds(5);

    /// <summary>
    /// The same after a single key. It may be the first one of the application: only then libX11 asks to be told about
    /// changes, and the X server hears of that when the application waits for the next event. One that is busy with the
    /// key until after the change misses it (measured: always).
    /// </summary>
    private static readonly TimeSpan SettlingTimeAfterKey = TimeSpan.FromMilliseconds(500);

    /// <summary>
    /// After this, a change of the keymap is announced a second time. libX11 forgets a change that arrives while it is
    /// just fetching the keymap: the application then types nothing, or the characters that were on the keys before. A
    /// fetch that began after the first announcement already has the new characters, and one from before is over by then.
    /// </summary>
    private static readonly TimeSpan RepeatAfter = TimeSpan.FromMilliseconds(100);
    private const int MaxAnnouncements = 3;

    /// <summary>What this class put onto keys without a character: two each (without and with Shift).</summary>
    private readonly Dictionary<int, (nuint Plain, nuint Shifted)> _borrowed = [];
    private long _settledAt;

    /// <summary>
    /// Returns when everything is typed. Only text with many characters that the layout does not have takes noticeable
    /// time (Chinese on a German layout: some thirteen seconds per 1000).
    /// </summary>
    public void Type(string text)
    {
        var keysyms = text.EnumerateRunes().Where(r => r.Value != '\r').Select(X11InputInjector.KeysymFor).ToList();
        var announced = 0;
        for (var next = 0; next < keysyms.Count;)
        {
            var pause = TimeSpan.Zero;
            lock (display.Gate)
            {
                if (display.IsBroken)
                {
                    return; // the X server is gone (see X11Display.IsBroken)
                }

                next = TypeNext(keysyms, next, ref pause, ref announced);
            }

            if (pause > TimeSpan.Zero)
            {
                Thread.Sleep(pause); // without the lock
            }
        }
    }

    /// <summary>
    /// A single key went down (caller holds the lock). The application has to look it up as well: text right after it must
    /// not change the keymap too early.
    /// </summary>
    public void NoteKeyPress() => SettleFor(SettlingTimeAfterKey);

    /// <summary>Takes the characters off the borrowed keys (caller holds the lock; the display must not be broken).</summary>
    public void GiveBack()
    {
        foreach (var keycode in _borrowed.Keys)
        {
            _ = X11Native.XChangeKeyboardMapping(display.Handle, keycode, 2, [0, 0], 1);
        }

        _borrowed.Clear();
        _ = X11Native.XSync(display.Handle, 0);
    }

    /// <summary>
    /// Types as many characters as fit onto the keys at once; returns where to go on, after <paramref name="pause"/>. If
    /// the keymap has to change first, nothing is typed yet: <paramref name="announced"/> says so to the next call. It
    /// counts, because somebody may change the layout at this moment, and the characters need other keys.
    /// </summary>
    private int TypeNext(List<nuint> keysyms, int start, ref TimeSpan pause, ref int announced)
    {
        RefreshKeymap();
        if (display.IsBroken || X11Native.XkbGetState(display.Handle, X11Native.UseCoreKeyboard, out var state) != 0)
        {
            return keysyms.Count;
        }

        var shift = X11Native.XKeysymToKeycode(display.Handle, ShiftKeysym);
        var altGr = X11Native.XKeysymToKeycode(display.Handle, AltGrKeysym);
        var free = FreeKeycodes();
        if (display.IsBroken)
        {
            return keysyms.Count;
        }

        var layout = LayoutStrokes(state.Group, altGr, free);
        var strokes = new List<Stroke>();
        var wanted = new Dictionary<nuint, Stroke>();
        foreach (var (keycode, (plain, shifted)) in _borrowed)
        {
            wanted.TryAdd(plain, new Stroke((byte)keycode, Shift: false, AltGr: false));
            wanted.TryAdd(shifted, new Stroke((byte)keycode, Shift: true, AltGr: false));
        }

        // The keymap changes before the first character, and once unless there are more foreign ones than free keys: a
        // program that still has key presses to look up when it changes may miss the change (libX11).
        var next = Plan(keysyms, start, layout, wanted, strokes, []);
        if (announced > 0 && next > start)
        {
            announced = 0;
            AnnounceBorrowed();
            if (display.IsBroken)
            {
                return keysyms.Count;
            }
        }
        else if (announced == MaxAnnouncements)
        {
            announced = 0;
            return start + 1; // the keys are taken away again and again: left out
        }
        else if (next < keysyms.Count)
        {
            pause = Settling();
            if (pause > TimeSpan.Zero)
            {
                return start;
            }

            strokes.Clear();
            wanted.Clear();
            next = Plan(keysyms, start, layout, wanted, strokes, free);
            if (next == start)
            {
                return start + 1; // no key to put it on: left out
            }

            Borrow(wanted);
            announced++;
            pause = RepeatAfter;
            return start;
        }

        var capsLock = (state.LockedModifiers & LockMask) != 0 ? X11Native.XKeysymToKeycode(display.Handle, CapsLockKeysym) : (byte)0;
        Tap(capsLock); // it would turn a typed password into capitals
        foreach (var stroke in strokes)
        {
            if (display.IsBroken)
            {
                return keysyms.Count; // the user logged out during a long text: the rest would overflow Xlib's request buffer
            }

            Press(stroke, shift, altGr);
        }

        Tap(capsLock);
        _ = X11Native.XSync(display.Handle, 0);
        SettleFor(SettlingTime + (SettlingTimePerCharacter * strokes.Count));
        return next;
    }

    private void SettleFor(TimeSpan time) =>
        _settledAt = Math.Max(_settledAt, Stopwatch.GetTimestamp() + (long)(time.TotalSeconds * Stopwatch.Frequency));

    /// <summary>How long applications still get to look up what was typed; nothing or less once they had enough time.</summary>
    private TimeSpan Settling() => Stopwatch.GetElapsedTime(Stopwatch.GetTimestamp(), _settledAt);

    /// <summary>
    /// Finds the keys for the characters from <paramref name="start"/> on, until one has none. Characters that the layout
    /// does not have go onto <paramref name="free"/> keys, two each (into <paramref name="wanted"/>).
    /// </summary>
    private static int Plan(
        List<nuint> keysyms, int start, Dictionary<nuint, Stroke> layout, Dictionary<nuint, Stroke> wanted, List<Stroke> strokes, List<int> free)
    {
        var used = 0;
        var next = start;
        for (; next < keysyms.Count; next++)
        {
            var keysym = keysyms[next];
            if (!layout.TryGetValue(keysym, out var stroke) && !wanted.TryGetValue(keysym, out stroke))
            {
                if (used == free.Count * 2)
                {
                    break;
                }

                stroke = new Stroke((byte)free[used / 2], Shift: used % 2 == 1, AltGr: false);
                used++;
                wanted[keysym] = stroke;
            }

            strokes.Add(stroke);
        }

        return next;
    }

    private void Borrow(Dictionary<nuint, Stroke> wanted)
    {
        foreach (var key in wanted.GroupBy(w => (int)w.Value.Keycode))
        {
            var plain = key.First(w => !w.Value.Shift).Key;
            var shifted = key.Where(w => w.Value.Shift).Select(w => w.Key).FirstOrDefault(plain);
            _borrowed[key.Key] = (plain, shifted);
        }

        AnnounceBorrowed();
    }

    /// <summary>Tells the X server what is on the borrowed keys, and it tells the applications.</summary>
    private void AnnounceBorrowed()
    {
        foreach (var (keycode, (plain, shifted)) in _borrowed)
        {
            _ = X11Native.XChangeKeyboardMapping(display.Handle, keycode, 2, [plain, shifted], 1);
        }

        _ = X11Native.XSync(display.Handle, 0);
    }

    /// <summary>Every character of the active layout (<paramref name="group"/>) with the key and modifiers that give it.</summary>
    private Dictionary<nuint, Stroke> LayoutStrokes(int group, byte altGr, List<int> free)
    {
        var strokes = new Dictionary<nuint, Stroke>();
        var altGrMask = altGr == 0 ? 0 : X11Native.XkbKeysymToModifiers(display.Handle, AltGrKeysym);
        _ = X11Native.XDisplayKeycodes(display.Handle, out var min, out var max);
        foreach (var (withShift, withAltGr) in new[] { (false, false), (true, false), (false, true), (true, true) })
        {
            if (withAltGr && altGrMask == 0)
            {
                break;
            }

            var state = ((uint)group << 13) | (withShift ? ShiftMask : 0) | (withAltGr ? altGrMask : 0);
            for (var keycode = min; keycode <= max; keycode++)
            {
                if (!free.Contains(keycode) && X11Native.XkbLookupKeySym(display.Handle, (byte)keycode, state, out _, out var keysym) && keysym != 0)
                {
                    strokes.TryAdd(keysym, new Stroke((byte)keycode, withShift, withAltGr));
                }
            }
        }

        return strokes;
    }

    /// <summary>Keys without a character, or with those this class put there. Forgets borrowed keys that a new layout took back.</summary>
    private List<int> FreeKeycodes()
    {
        var free = new List<int>();
        _ = X11Native.XDisplayKeycodes(display.Handle, out var min, out var max);
        var mapping = X11Native.XGetKeyboardMapping(display.Handle, (byte)min, max - min + 1, out var perKeycode);
        if (mapping == 0)
        {
            return free;
        }

        try
        {
            for (var keycode = max; keycode >= min; keycode--)
            {
                var keysyms = Enumerable.Range(0, perKeycode)
                    .Select(level => (nuint)Marshal.ReadIntPtr(mapping, (((keycode - min) * perKeycode) + level) * IntPtr.Size))
                    .ToList();
                if (_borrowed.TryGetValue(keycode, out var own) && keysyms.Contains(own.Plain) && keysyms.Contains(own.Shifted))
                {
                    free.Add(keycode);
                    continue;
                }

                _borrowed.Remove(keycode);
                if (keysyms.All(k => k == 0))
                {
                    free.Add(keycode);
                }
            }
        }
        finally
        {
            _ = X11Native.XFree(mapping);
        }

        return free;
    }

    /// <summary>
    /// Xlib keeps a copy of the keymap and learns of changes only through events, which nobody reads on this connection:
    /// after the user switched to another layout, it would still answer for the old one.
    /// </summary>
    private unsafe void RefreshKeymap()
    {
        var xevent = stackalloc long[32];
        while (!display.IsBroken && X11Native.XPending(display.Handle) > 0)
        {
            _ = X11Native.XNextEvent(display.Handle, xevent);
            if (*(int*)xevent == X11Native.MappingNotify)
            {
                _ = X11Native.XRefreshKeyboardMapping(xevent);
            }
        }
    }

    private void Press(Stroke stroke, byte shift, byte altGr)
    {
        if (stroke.Shift)
        {
            _ = X11Native.XTestFakeKeyEvent(display.Handle, shift, true, 0);
        }

        if (stroke.AltGr)
        {
            _ = X11Native.XTestFakeKeyEvent(display.Handle, altGr, true, 0);
        }

        Tap(stroke.Keycode);
        if (stroke.AltGr)
        {
            _ = X11Native.XTestFakeKeyEvent(display.Handle, altGr, false, 0);
        }

        if (stroke.Shift)
        {
            _ = X11Native.XTestFakeKeyEvent(display.Handle, shift, false, 0);
        }
    }

    private void Tap(byte keycode)
    {
        if (keycode != 0)
        {
            _ = X11Native.XTestFakeKeyEvent(display.Handle, keycode, true, 0);
            _ = X11Native.XTestFakeKeyEvent(display.Handle, keycode, false, 0);
        }
    }

    private readonly record struct Stroke(byte Keycode, bool Shift, bool AltGr);
}
