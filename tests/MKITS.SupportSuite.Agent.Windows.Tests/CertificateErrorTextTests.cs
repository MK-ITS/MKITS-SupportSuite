// SPDX-License-Identifier: AGPL-3.0-only
// Copyright (C) MK-ITSolutions and contributors

using System.Globalization;
using MKITS.SupportSuite.Agent.Core.Sessions;
using MKITS.SupportSuite.Agent.Windows.UI;

namespace MKITS.SupportSuite.Agent.Windows.Tests;

public sealed class CertificateErrorTextTests
{
    [Theory]
    [InlineData("en", "Saturday, March 12, 2016")]
    [InlineData("de", "Samstag, 12. März 2016")]
    public void ForError_CertificateInvalid_ShowsWhatTheComputerIsSetTo(string language, string date)
    {
        var (culture, uiCulture) = (CultureInfo.CurrentCulture, CultureInfo.CurrentUICulture);
        try
        {
            CultureInfo.CurrentUICulture = CultureInfo.GetCultureInfo(language);
            CultureInfo.CurrentCulture = CultureInfo.GetCultureInfo(language == "de" ? "de-DE" : "en-US");

            Assert.Contains(date, UiText.ForError(ConnectionErrors.CertificateInvalid, new WrongClock()), StringComparison.Ordinal);
        }
        finally
        {
            (CultureInfo.CurrentCulture, CultureInfo.CurrentUICulture) = (culture, uiCulture);
        }
    }

    private sealed class WrongClock : TimeProvider
    {
        public override TimeZoneInfo LocalTimeZone => TimeZoneInfo.Utc;

        public override DateTimeOffset GetUtcNow() => new(2016, 3, 12, 14, 0, 0, TimeSpan.Zero);
    }
}
