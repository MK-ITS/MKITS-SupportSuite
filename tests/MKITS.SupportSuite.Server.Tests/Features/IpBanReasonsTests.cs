// SPDX-License-Identifier: AGPL-3.0-only
// Copyright (C) MK-ITSolutions and contributors

using System.Globalization;
using System.Reflection;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Localization;
using MKITS.SupportSuite.Server.Features.IpBans;

namespace MKITS.SupportSuite.Server.Tests.Features;

public sealed class IpBanReasonsTests(MkitsWebApplicationFactory factory) : IClassFixture<MkitsWebApplicationFactory>
{
    [Fact]
    public void EveryFailureKind_IsListed_AndHasAText()
    {
        var localizer = factory.Services.GetRequiredService<IStringLocalizer<SharedResource>>();
        var constants = typeof(FailureKinds).GetFields(BindingFlags.Public | BindingFlags.Static)
            .Where(f => f.IsLiteral)
            .Select(f => (string)f.GetRawConstantValue()!);

        Assert.Equal(constants.Order(StringComparer.Ordinal), FailureKinds.All.Order(StringComparer.Ordinal));
        Assert.All(FailureKinds.All, kind => Assert.False(localizer["IpBans_Reason_" + kind].ResourceNotFound, kind));
    }

    [Fact]
    public void DescribeAndMatching_UseTheCurrentLanguage_AndLeaveAdminsReasonsAlone()
    {
        var localizer = factory.Services.GetRequiredService<IStringLocalizer<SharedResource>>();
        var previous = CultureInfo.CurrentUICulture;
        try
        {
            CultureInfo.CurrentUICulture = CultureInfo.GetCultureInfo("de");

            Assert.Equal("Automatisch: falscher Sitzungscode", IpBanReasons.Describe("auto:session_code", localizer));
            Assert.Equal("auto:from_a_newer_version", IpBanReasons.Describe("auto:from_a_newer_version", localizer));
            Assert.Equal("office printer", IpBanReasons.Describe("office printer", localizer));
            Assert.Equal("auto:session_code", Assert.Single(IpBanReasons.Matching(" SITZUNGSCODE ", localizer)));
            Assert.Empty(IpBanReasons.Matching(" ", localizer));
        }
        finally
        {
            CultureInfo.CurrentUICulture = previous;
        }
    }
}
