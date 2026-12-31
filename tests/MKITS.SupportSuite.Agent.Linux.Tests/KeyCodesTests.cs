// SPDX-License-Identifier: AGPL-3.0-only
// Copyright (C) MK-ITSolutions and contributors

using MKITS.SupportSuite.Agent.Core.Features;
using MKITS.SupportSuite.Agent.Linux.Platform;

namespace MKITS.SupportSuite.Agent.Linux.Tests;

/// <summary>
/// Scan codes whose evdev number differs (linux/input-event-codes.h): taken over as they are, F13 (0x64) would press
/// the right Alt key (evdev 100) and the number pad's equals sign (0x59) a key that does not exist.
/// </summary>
public sealed class KeyCodesTests
{
    [Theory]
    [InlineData("KeyA", 30)]
    [InlineData("IntlBackslash", 86)]
    [InlineData("NumpadEqual", 117)]
    [InlineData("F13", 183)]
    [InlineData("F23", 193)]
    [InlineData("F24", 194)]
    [InlineData("KanaMode", 93)]
    [InlineData("Convert", 92)]
    [InlineData("NonConvert", 94)]
    [InlineData("NumpadComma", 121)]
    [InlineData("OSLeft", 125)]
    [InlineData("NumLock", 69)]
    [InlineData("Pause", 119)]
    public void FromCode_MapsToTheEvdevKey(string code, int evdev) => Assert.Equal(evdev, KeyCodes.FromCode(code));

    [Fact]
    public void FromCode_EveryKnownScanCode_HasAnEvdevKey()
    {
        // Extended keys need an entry of their own; a new one without it would be dropped silently on Linux.
        foreach (var code in ScanCodes.KnownCodes)
        {
            Assert.True(KeyCodes.FromCode(code) is > 0 and < 256, code);
        }
    }
}
