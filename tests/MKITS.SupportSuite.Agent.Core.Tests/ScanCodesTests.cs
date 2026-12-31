// SPDX-License-Identifier: AGPL-3.0-only
// Copyright (C) MK-ITSolutions and contributors

using MKITS.SupportSuite.Agent.Core.Features;

namespace MKITS.SupportSuite.Agent.Core.Tests;

public sealed class ScanCodesTests
{
    [Theory]
    [InlineData("KeyA", (ushort)0x1E, false)]
    [InlineData("Enter", (ushort)0x1C, false)]
    [InlineData("NumpadEnter", (ushort)0xE01C, true)]
    [InlineData("ArrowLeft", (ushort)0xE04B, true)]
    [InlineData("MetaLeft", (ushort)0xE05B, true)]
    [InlineData("IntlBackslash", (ushort)0x56, false)]
    [InlineData("F13", (ushort)0x64, false)]
    [InlineData("F24", (ushort)0x76, false)]
    [InlineData("NumpadEqual", (ushort)0x59, false)]
    [InlineData("NumpadComma", (ushort)0x7E, false)]
    [InlineData("Convert", (ushort)0x79, false)]
    [InlineData("OSLeft", (ushort)0xE05B, true)]
    [InlineData("NumLock", (ushort)0x45, false)]
    [InlineData("Pause", (ushort)0xE11D, false)]
    public void FromCode_KnownKeys(string code, ushort expected, bool extended)
    {
        var scanCode = ScanCodes.FromCode(code);

        Assert.Equal(expected, scanCode);
        Assert.Equal(extended, ScanCodes.IsExtended(scanCode!.Value));
    }

    [Theory]
    [InlineData(null)]
    [InlineData("")]
    [InlineData("keya")]
    [InlineData("Unidentified")]
    public void FromCode_Unknown_ReturnsNull(string? code)
    {
        Assert.Null(ScanCodes.FromCode(code));
    }
}
