// SPDX-License-Identifier: AGPL-3.0-only
// Copyright (C) MK-ITSolutions and contributors

using System.Collections.Frozen;

namespace MKITS.SupportSuite.Agent.Core.Features;

/// <summary>
/// W3C <c>KeyboardEvent.code</c> → PC scan code set 1 (what Windows <c>SendInput</c> with <c>KEYEVENTF_SCANCODE</c>
/// expects; Linux evdev key codes are identical for the non-extended keys). Extended keys have <c>0xE0</c> in the high byte.
/// Physical keys are layout-independent, so the customer's keyboard layout decides which character is produced.
/// </summary>
public static class ScanCodes
{
    public const ushort ExtendedPrefix = 0xE000;

    /// <summary>The first two bytes of the only key with an <c>0xE1</c> sequence (E1 1D 45); platforms press it by its name.</summary>
    public const ushort Pause = 0xE11D;

    private static readonly FrozenDictionary<string, ushort> Map = new Dictionary<string, ushort>(StringComparer.Ordinal)
    {
        ["Escape"] = 0x01,
        ["Digit1"] = 0x02,
        ["Digit2"] = 0x03,
        ["Digit3"] = 0x04,
        ["Digit4"] = 0x05,
        ["Digit5"] = 0x06,
        ["Digit6"] = 0x07,
        ["Digit7"] = 0x08,
        ["Digit8"] = 0x09,
        ["Digit9"] = 0x0A,
        ["Digit0"] = 0x0B,
        ["Minus"] = 0x0C,
        ["Equal"] = 0x0D,
        ["Backspace"] = 0x0E,
        ["Tab"] = 0x0F,
        ["KeyQ"] = 0x10,
        ["KeyW"] = 0x11,
        ["KeyE"] = 0x12,
        ["KeyR"] = 0x13,
        ["KeyT"] = 0x14,
        ["KeyY"] = 0x15,
        ["KeyU"] = 0x16,
        ["KeyI"] = 0x17,
        ["KeyO"] = 0x18,
        ["KeyP"] = 0x19,
        ["BracketLeft"] = 0x1A,
        ["BracketRight"] = 0x1B,
        ["Enter"] = 0x1C,
        ["ControlLeft"] = 0x1D,
        ["KeyA"] = 0x1E,
        ["KeyS"] = 0x1F,
        ["KeyD"] = 0x20,
        ["KeyF"] = 0x21,
        ["KeyG"] = 0x22,
        ["KeyH"] = 0x23,
        ["KeyJ"] = 0x24,
        ["KeyK"] = 0x25,
        ["KeyL"] = 0x26,
        ["Semicolon"] = 0x27,
        ["Quote"] = 0x28,
        ["Backquote"] = 0x29,
        ["ShiftLeft"] = 0x2A,
        ["Backslash"] = 0x2B,
        ["KeyZ"] = 0x2C,
        ["KeyX"] = 0x2D,
        ["KeyC"] = 0x2E,
        ["KeyV"] = 0x2F,
        ["KeyB"] = 0x30,
        ["KeyN"] = 0x31,
        ["KeyM"] = 0x32,
        ["Comma"] = 0x33,
        ["Period"] = 0x34,
        ["Slash"] = 0x35,
        ["ShiftRight"] = 0x36,
        ["NumpadMultiply"] = 0x37,
        ["AltLeft"] = 0x38,
        ["Space"] = 0x39,
        ["CapsLock"] = 0x3A,
        ["F1"] = 0x3B,
        ["F2"] = 0x3C,
        ["F3"] = 0x3D,
        ["F4"] = 0x3E,
        ["F5"] = 0x3F,
        ["F6"] = 0x40,
        ["F7"] = 0x41,
        ["F8"] = 0x42,
        ["F9"] = 0x43,
        ["F10"] = 0x44,
        ["NumLock"] = 0x45, // not extended, although Windows reports it so: with the prefix it is no key at all
        ["Pause"] = Pause,
        ["ScrollLock"] = 0x46,
        ["Numpad7"] = 0x47,
        ["Numpad8"] = 0x48,
        ["Numpad9"] = 0x49,
        ["NumpadSubtract"] = 0x4A,
        ["Numpad4"] = 0x4B,
        ["Numpad5"] = 0x4C,
        ["Numpad6"] = 0x4D,
        ["NumpadAdd"] = 0x4E,
        ["Numpad1"] = 0x4F,
        ["Numpad2"] = 0x50,
        ["Numpad3"] = 0x51,
        ["Numpad0"] = 0x52,
        ["NumpadDecimal"] = 0x53,
        ["IntlBackslash"] = 0x56,
        ["F11"] = 0x57,
        ["F12"] = 0x58,
        ["NumpadEqual"] = 0x59,
        ["F13"] = 0x64,
        ["F14"] = 0x65,
        ["F15"] = 0x66,
        ["F16"] = 0x67,
        ["F17"] = 0x68,
        ["F18"] = 0x69,
        ["F19"] = 0x6A,
        ["F20"] = 0x6B,
        ["F21"] = 0x6C,
        ["F22"] = 0x6D,
        ["F23"] = 0x6E,
        ["KanaMode"] = 0x70,
        ["IntlRo"] = 0x73,
        ["F24"] = 0x76,
        ["Convert"] = 0x79,
        ["NonConvert"] = 0x7B,
        ["IntlYen"] = 0x7D,
        ["NumpadComma"] = 0x7E,
        ["NumpadEnter"] = 0xE01C,
        ["ControlRight"] = 0xE01D,
        ["NumpadDivide"] = 0xE035,
        ["PrintScreen"] = 0xE037,
        ["AltRight"] = 0xE038,
        ["Home"] = 0xE047,
        ["ArrowUp"] = 0xE048,
        ["PageUp"] = 0xE049,
        ["ArrowLeft"] = 0xE04B,
        ["ArrowRight"] = 0xE04D,
        ["End"] = 0xE04F,
        ["ArrowDown"] = 0xE050,
        ["PageDown"] = 0xE051,
        ["Insert"] = 0xE052,
        ["Delete"] = 0xE053,
        ["MetaLeft"] = 0xE05B,
        ["MetaRight"] = 0xE05C,
        ["OSLeft"] = 0xE05B, // Firefox before version 118 named the Windows / Command keys so
        ["OSRight"] = 0xE05C,
        ["ContextMenu"] = 0xE05D,
    }.ToFrozenDictionary(StringComparer.Ordinal);

    /// <summary>Every W3C key code with a scan code (for tests of the platform maps).</summary>
    public static IEnumerable<string> KnownCodes => Map.Keys;

    /// <summary>Scan code for a W3C key code, or <c>null</c> if the key is unknown (it is then ignored).</summary>
    public static ushort? FromCode(string? code) => code is not null && Map.TryGetValue(code, out var scanCode) ? scanCode : null;

    public static bool IsExtended(ushort scanCode) => (scanCode & 0xFF00) == ExtendedPrefix;
}
