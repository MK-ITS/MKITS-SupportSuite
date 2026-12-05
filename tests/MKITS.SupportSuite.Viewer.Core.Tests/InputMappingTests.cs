// SPDX-License-Identifier: AGPL-3.0-only
// Copyright (C) MK-ITSolutions and contributors

using MKITS.SupportSuite.Viewer.Core.Input;

namespace MKITS.SupportSuite.Viewer.Core.Tests;

public sealed class InputMappingTests
{
    [Theory]
    [InlineData("A", "KeyA")]
    [InlineData("Z", "KeyZ")]
    [InlineData("Digit1", "Digit1")]
    [InlineData("NumPad0", "Numpad0")]
    [InlineData("NumPadEnter", "NumpadEnter")]
    [InlineData("NumPadDecimal", "NumpadDecimal")]
    [InlineData("ControlLeft", "ControlLeft")]
    [InlineData("MetaRight", "MetaRight")]
    [InlineData("ArrowUp", "ArrowUp")]
    [InlineData("IntlBackslash", "IntlBackslash")]
    [InlineData("F12", "F12")]
    public void KeyCode_FollowsW3C(string physicalKey, string expected) => Assert.Equal(expected, InputMapping.KeyCode(physicalKey));

    [Theory]
    [InlineData(null)]
    [InlineData("")]
    [InlineData("None")]
    public void KeyCode_None_IsNull(string? physicalKey) => Assert.Null(InputMapping.KeyCode(physicalKey));

    [Fact]
    public void ModifierAndButtonBits_MatchTheProtocol()
    {
        Assert.Equal(0u, InputMapping.ModifierBits(false, false, false, false));
        Assert.Equal(15u, InputMapping.ModifierBits(true, true, true, true));
        Assert.Equal(2u | 4u, InputMapping.ModifierBits(false, true, true, false));

        Assert.Equal(1u, InputMapping.ButtonMask(true, false, false, false, false));
        Assert.Equal(2u | 4u, InputMapping.ButtonMask(false, true, true, false, false));
        Assert.Equal(8u | 16u, InputMapping.ButtonMask(false, false, false, true, true));
    }

    [Theory]
    [InlineData(0, 0)]
    [InlineData(1, 1)]
    [InlineData(-1, -1)]
    [InlineData(0.1, 1)]
    [InlineData(-0.2, -1)]
    [InlineData(3, 3)]
    [InlineData(1e9, 100)]
    [InlineData(double.NaN, 0)]
    public void WheelNotches_CountsAtLeastOneAndCaps(double delta, int expected) => Assert.Equal(expected, InputMapping.WheelNotches(delta));

    [Fact]
    public void ContentBox_LetterboxesAndCenters()
    {
        // 1920×1080 in a 1000×1000 element: full width, 562.5 high, centered vertically.
        var (left, top, width, height) = InputMapping.ContentBox(1000, 1000, 1920, 1080);
        Assert.Equal(0, left, precision: 9);
        Assert.Equal(1000, width, precision: 9);
        Assert.Equal(562.5, height, precision: 9);
        Assert.Equal((1000 - 562.5) / 2, top, precision: 9);

        Assert.Equal((0d, 0d, 800d, 600d), InputMapping.ContentBox(800, 600, 0, 0));
    }

    [Fact]
    public void Normalize_ScalesAndClamps()
    {
        Assert.Equal((0u, 0u), InputMapping.Normalize(0, 0, 100, 50));
        Assert.Equal((65535u, 65535u), InputMapping.Normalize(100, 50, 100, 50));
        Assert.Equal((32768u, 32768u), InputMapping.Normalize(50, 25, 100, 50));
        Assert.Equal((0u, 65535u), InputMapping.Normalize(-10, 500, 100, 50)); // outside the image: clamped
        Assert.Equal((0u, 0u), InputMapping.Normalize(0, 0, 0, 0));
    }
}
