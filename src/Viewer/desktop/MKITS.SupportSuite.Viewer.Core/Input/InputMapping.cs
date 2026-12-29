// SPDX-License-Identifier: AGPL-3.0-only
// Copyright (C) MK-ITSolutions and contributors

namespace MKITS.SupportSuite.Viewer.Core.Input;

/// <summary>
/// Turns local input into protocol values (docs/protocol.md §5, <c>session.proto</c>) – the same rules as the browser
/// viewer's <c>display.ts</c>, so the agent sees identical input from both viewers.
/// </summary>
public static class InputMapping
{
    /// <summary>Largest normalized coordinate (0..65535 per monitor).</summary>
    public const int MaxCoordinate = 65535;

    /// <summary>
    /// W3C <c>KeyboardEvent.code</c> for a physical key name as the UI toolkit reports it. Avalonia's <c>PhysicalKey</c>
    /// follows the W3C names except for letters (<c>A</c> → <c>KeyA</c>) and the number pad (<c>NumPad1</c> →
    /// <c>Numpad1</c>). Returns <c>null</c> for keys without a code (<c>None</c>, empty).
    /// </summary>
    public static string? KeyCode(string? physicalKeyName)
    {
        if (string.IsNullOrEmpty(physicalKeyName) || physicalKeyName == "None")
        {
            return null;
        }

        if (physicalKeyName.Length == 1 && char.IsAsciiLetterUpper(physicalKeyName[0]))
        {
            return "Key" + physicalKeyName;
        }

        return physicalKeyName.StartsWith("NumPad", StringComparison.Ordinal)
            ? "Numpad" + physicalKeyName["NumPad".Length..]
            : physicalKeyName;
    }

    /// <summary><c>KeyEvent.modifiers</c>: bit 0 shift, 1 ctrl, 2 alt, 3 meta.</summary>
    public static uint ModifierBits(bool shift, bool control, bool alt, bool meta) =>
        (shift ? 1u : 0) | (control ? 2u : 0) | (alt ? 4u : 0) | (meta ? 8u : 0);

    /// <summary><c>PointerEvent.buttons</c>: bit 0 left, 1 right, 2 middle, 3 back, 4 forward.</summary>
    public static uint ButtonMask(bool left, bool right, bool middle, bool back, bool forward) =>
        (left ? 1u : 0) | (right ? 2u : 0) | (middle ? 4u : 0) | (back ? 8u : 0) | (forward ? 16u : 0);

    /// <summary>
    /// Wheel notches for <c>PointerEvent.wheel_x/wheel_y</c> from a toolkit delta in lines (one notch = 1.0; the sign
    /// is kept – the caller orients it: protocol <c>wheel_y</c> &gt; 0 scrolls up, <c>wheel_x</c> &gt; 0 scrolls right).
    /// Small deltas still count as one notch; huge ones are capped. For a stream of events use
    /// <see cref="WheelAccumulator"/>, which sums up the tiny deltas of a touchpad.
    /// </summary>
    public static int WheelNotches(double delta) =>
        delta == 0 || double.IsNaN(delta) ? 0 : Math.Sign(delta) * Math.Max(1, (int)Math.Round(Math.Min(Math.Abs(delta), 100)));

    /// <summary>
    /// The area of an element that shows an image scaled to fit (letterboxed, aspect ratio kept): offsets and size
    /// relative to the element. Without an image the whole element.
    /// </summary>
    public static (double Left, double Top, double Width, double Height) ContentBox(double elementWidth, double elementHeight, double imageWidth, double imageHeight)
    {
        if (imageWidth <= 0 || imageHeight <= 0)
        {
            return (0, 0, elementWidth, elementHeight);
        }

        var scale = Math.Min(elementWidth / imageWidth, elementHeight / imageHeight);
        var width = imageWidth * scale;
        var height = imageHeight * scale;
        return ((elementWidth - width) / 2, (elementHeight - height) / 2, width, height);
    }

    /// <summary>A position inside the image area as protocol coordinates (clamped to 0..65535).</summary>
    public static (uint X, uint Y) Normalize(double offsetX, double offsetY, double displayWidth, double displayHeight)
    {
        static uint Clamp(double value) => (uint)Math.Clamp(Math.Round(value), 0, MaxCoordinate);
        return (Clamp(offsetX / Math.Max(1, displayWidth) * MaxCoordinate), Clamp(offsetY / Math.Max(1, displayHeight) * MaxCoordinate));
    }
}
