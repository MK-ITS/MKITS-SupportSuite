// SPDX-License-Identifier: AGPL-3.0-only
// Copyright (C) MK-ITSolutions and contributors

using MKITS.SupportSuite.Agent.Core.Features;

namespace MKITS.SupportSuite.Agent.Linux.Platform;

/// <summary>
/// W3C <c>KeyboardEvent.code</c> → Linux evdev key code. Non-extended PC scan codes (set 1) are identical to evdev
/// codes except a few international keys; the extended (<c>0xE0</c>) keys have their own evdev numbers.
/// </summary>
internal static class KeyCodes
{
    private static readonly Dictionary<ushort, int> Different = new()
    {
        [0x59] = 117,   // KEY_KPEQUAL
        [0x64] = 183,   // KEY_F13
        [0x65] = 184,   // KEY_F14
        [0x66] = 185,   // KEY_F15
        [0x67] = 186,   // KEY_F16
        [0x68] = 187,   // KEY_F17
        [0x69] = 188,   // KEY_F18
        [0x6A] = 189,   // KEY_F19
        [0x6B] = 190,   // KEY_F20
        [0x6C] = 191,   // KEY_F21
        [0x6D] = 192,   // KEY_F22
        [0x6E] = 193,   // KEY_F23
        [0x70] = 93,    // KEY_KATAKANAHIRAGANA (KanaMode)
        [0x73] = 89,    // KEY_RO (IntlRo)
        [0x76] = 194,   // KEY_F24
        [0x79] = 92,    // KEY_HENKAN (Convert)
        [0x7B] = 94,    // KEY_MUHENKAN (NonConvert)
        [0x7D] = 124,   // KEY_YEN (IntlYen)
        [0x7E] = 121,   // KEY_KPCOMMA
        [0xE01C] = 96,  // KEY_KPENTER
        [0xE01D] = 97,  // KEY_RIGHTCTRL
        [0xE035] = 98,  // KEY_KPSLASH
        [0xE037] = 99,  // KEY_SYSRQ (PrintScreen)
        [0xE038] = 100, // KEY_RIGHTALT
        [0xE047] = 102, // KEY_HOME
        [0xE048] = 103, // KEY_UP
        [0xE049] = 104, // KEY_PAGEUP
        [0xE04B] = 105, // KEY_LEFT
        [0xE04D] = 106, // KEY_RIGHT
        [0xE04F] = 107, // KEY_END
        [0xE050] = 108, // KEY_DOWN
        [0xE051] = 109, // KEY_PAGEDOWN
        [0xE052] = 110, // KEY_INSERT
        [0xE053] = 111, // KEY_DELETE
        [0xE05B] = 125, // KEY_LEFTMETA
        [0xE05C] = 126, // KEY_RIGHTMETA
        [0xE05D] = 127, // KEY_COMPOSE (context menu)
        [ScanCodes.Pause] = 119, // KEY_PAUSE
    };

    public static int? FromCode(string? code)
    {
        if (ScanCodes.FromCode(code) is not { } scanCode)
        {
            return null;
        }

        if (Different.TryGetValue(scanCode, out var evdev))
        {
            return evdev;
        }

        return ScanCodes.IsExtended(scanCode) ? null : scanCode;
    }
}
