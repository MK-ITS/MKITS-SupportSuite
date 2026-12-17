// SPDX-License-Identifier: AGPL-3.0-only
// Copyright (C) MK-ITSolutions and contributors

namespace MKITS.SupportSuite.Viewer.Core.Input;

/// <summary>
/// Keys and mouse buttons the viewer reported as pressed. When the session view loses focus (Alt+Tab, a click on the
/// toolbar) or the pointer capture, their release never reaches it, so the remote computer would keep them pressed – a
/// stuck Alt turns every later click into Alt+click. <see cref="Release"/> returns what to release and forgets it.
/// The same rules as <c>HeldInput</c> in the browser viewer's <c>display.ts</c>.
/// </summary>
public sealed class HeldInput
{
    private readonly HashSet<string> _keys = new(StringComparer.Ordinal);
    private uint _buttons;
    private uint _x;
    private uint _y;

    public void Key(string code, bool down)
    {
        ArgumentNullException.ThrowIfNull(code);
        if (down)
        {
            _keys.Add(code);
        }
        else
        {
            _keys.Remove(code);
        }
    }

    public void Mouse(uint x, uint y, uint buttons)
    {
        _x = x;
        _y = y;
        _buttons = buttons;
    }

    /// <summary>
    /// The keys still pressed (only with <paramref name="keys"/>; a lost pointer capture must not release a Shift held
    /// for Shift+click) and, if a button is pressed, the position to release it at. Clears what it returns.
    /// </summary>
    public HeldRelease Release(bool keys)
    {
        string[] codes = keys ? [.. _keys] : [];
        if (keys)
        {
            _keys.Clear();
        }

        (uint X, uint Y)? position = _buttons != 0 ? (_x, _y) : null;
        _buttons = 0;
        return new HeldRelease(codes, position);
    }
}

/// <summary>What <see cref="HeldInput.Release"/> found still pressed.</summary>
/// <param name="Keys">Key codes to send a release for.</param>
/// <param name="ReleaseAt">Where to send a pointer event without buttons, or <c>null</c> if no button is pressed.</param>
public sealed record HeldRelease(IReadOnlyList<string> Keys, (uint X, uint Y)? ReleaseAt);
