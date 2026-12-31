// SPDX-License-Identifier: AGPL-3.0-only
// Copyright (C) MK-ITSolutions and contributors

using System.Globalization;

namespace MKITS.SupportSuite.Agent.Linux.Tests;

/// <summary>A failed transfer says why when the reason is one the user can act on, in both languages.</summary>
public sealed class FileFailureTextTests
{
    [Theory]
    [InlineData("en", "disk_full", "not enough space")]
    [InlineData("de", "disk_full", "nicht genug Platz")]
    [InlineData("en", "io", "could not be read or saved")]
    [InlineData("en", "too_large", "4 GB")]
    [InlineData("de", "timeout", "nicht mehr geantwortet")]
    [InlineData("en", "checksum", "damaged")]
    [InlineData("de", "connection", "Verbindung")]
    public void ForTransferFailure_KnownReason_NamesFileAndReason(string language, string reason, string expected)
    {
        var text = InCulture(language, () => Ui.ForTransferFailure("report.pdf", reason));

        Assert.Contains("report.pdf", text, StringComparison.Ordinal);
        Assert.Contains(expected, text, StringComparison.Ordinal);
    }

    [Theory]
    [InlineData("something_new")]
    [InlineData("../../etc")]
    [InlineData("")]
    public void ForTransferFailure_UnknownReason_FallsBackToTheNameOnly(string reason)
    {
        var text = InCulture("en", () => Ui.ForTransferFailure("report.pdf", reason));

        Assert.Equal("File transfer failed: report.pdf", text);
    }

    private static string InCulture(string language, Func<string> read)
    {
        var previous = CultureInfo.CurrentUICulture;
        CultureInfo.CurrentUICulture = CultureInfo.GetCultureInfo(language);
        try
        {
            return read();
        }
        finally
        {
            CultureInfo.CurrentUICulture = previous;
        }
    }
}
