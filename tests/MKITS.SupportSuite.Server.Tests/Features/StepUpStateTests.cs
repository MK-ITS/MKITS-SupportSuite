// SPDX-License-Identifier: AGPL-3.0-only
// Copyright (C) MK-ITSolutions and contributors

using MKITS.SupportSuite.Server.Features.Identity;
using MKITS.SupportSuite.Server.Tests.TestSupport;

namespace MKITS.SupportSuite.Server.Tests.Features;

public sealed class StepUpStateTests
{
    [Fact]
    public void Confirmation_CoversTenMinutes_ThenAsksAgain()
    {
        var time = new ManualTimeProvider();
        var state = new StepUpState(time);
        Assert.False(state.IsFresh); // never confirmed in this circuit

        state.MarkConfirmed();
        time.Advance(StepUpState.Validity - TimeSpan.FromSeconds(1));
        Assert.True(state.IsFresh);

        time.Advance(TimeSpan.FromSeconds(1));
        Assert.False(state.IsFresh);

        state.MarkConfirmed();
        state.Clear(); // e.g. the account was disabled meanwhile
        Assert.False(state.IsFresh);
    }
}
