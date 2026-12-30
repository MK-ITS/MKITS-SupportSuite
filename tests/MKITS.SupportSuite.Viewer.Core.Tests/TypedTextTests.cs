// SPDX-License-Identifier: AGPL-3.0-only
// Copyright (C) MK-ITSolutions and contributors

using MKITS.SupportSuite.Viewer.Core.Input;

namespace MKITS.SupportSuite.Viewer.Core.Tests;

public sealed class TypedTextTests
{
    [Theory]
    [InlineData("Secret123\r\n", "Secret123")]
    [InlineData("line 1\r\nline 2\rline 3\n\n", "line 1\nline 2\nline 3")]
    [InlineData("\n", "")]
    [InlineData("  spaces stay  ", "  spaces stay  ")]
    public void Prepare_DropsTheTrailingLineBreak_AndUnifiesLineEnds(string text, string expected) =>
        Assert.Equal(expected, TypedText.Prepare(text));
}
