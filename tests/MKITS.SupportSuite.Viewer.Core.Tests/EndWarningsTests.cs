// SPDX-License-Identifier: AGPL-3.0-only
// Copyright (C) MK-ITSolutions and contributors

using MKITS.SupportSuite.Viewer.Core.Sessions;

namespace MKITS.SupportSuite.Viewer.Core.Tests;

public sealed class EndWarningsTests
{
    [Fact]
    public void For_WarnsFifteenFiveAndOneMinuteBefore()
    {
        var endsIn = TimeSpan.FromHours(8);

        Assert.Equal(
            [(endsIn - TimeSpan.FromMinutes(15), 15), (endsIn - TimeSpan.FromMinutes(5), 5), (endsIn - TimeSpan.FromMinutes(1), 1)],
            EndWarnings.For(endsIn));
    }

    [Fact]
    public void For_OpenedLate_WarnsAtOnce_ThenAtTheRemainingMarks()
    {
        Assert.Equal(
            [(TimeSpan.Zero, 10), (TimeSpan.FromMinutes(5), 5), (TimeSpan.FromMinutes(9), 1)],
            EndWarnings.For(TimeSpan.FromMinutes(10)));
        Assert.Equal(
            [(TimeSpan.Zero, 5), (TimeSpan.FromMinutes(3.5), 1)],
            EndWarnings.For(TimeSpan.FromMinutes(4.5)));
    }

    [Fact]
    public void For_NoTimeLeft_SaysNothing() => Assert.Empty(EndWarnings.For(TimeSpan.Zero));
}
