// SPDX-License-Identifier: AGPL-3.0-only
// Copyright (C) MK-ITSolutions and contributors

using System.Globalization;
using MKITS.SupportSuite.Common.Files;

namespace MKITS.SupportSuite.Common.Tests;

public sealed class TransferFilesFormatSizeTests
{
    [Theory]
    [InlineData(0L, "0 KB")]
    [InlineData(1536L, "1.5 KB")]
    [InlineData(5L * 1024 * 1024, "5 MB")]
    [InlineData(1536L * 1024 * 1024, "1.5 GB")]
    [InlineData(TransferFiles.MaxFileSize, "4 GB")]
    public void FormatSize_PicksTheUnit(long bytes, string expected) =>
        Assert.Equal(expected, TransferFiles.FormatSize(bytes, CultureInfo.InvariantCulture));

    [Fact]
    public void FormatSize_GermanCulture_UsesTheDecimalComma() =>
        Assert.Equal("1,5 GB", TransferFiles.FormatSize(1536L * 1024 * 1024, CultureInfo.GetCultureInfo("de-DE")));
}
