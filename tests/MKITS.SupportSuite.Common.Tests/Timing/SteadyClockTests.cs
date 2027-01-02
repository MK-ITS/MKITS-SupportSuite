// SPDX-License-Identifier: AGPL-3.0-only
// Copyright (C) MK-ITSolutions and contributors

using MKITS.SupportSuite.Common.Timing;

namespace MKITS.SupportSuite.Common.Tests.Timing;

public sealed class SteadyClockTests
{
    [Fact]
    public void GetSteadyTime_FollowsTheTimestamps_NotTheClock()
    {
        var clock = new Clock();
        var before = clock.GetSteadyTime();

        clock.Now = clock.Now.AddYears(-10);
        Assert.Equal(before, clock.GetSteadyTime());

        clock.Milliseconds += 1500;
        Assert.Equal(TimeSpan.FromMilliseconds(1500), clock.GetSteadyTime() - before);
    }

    [Fact]
    public void GetSteadyTime_RightAfterTheComputerStarted_NeverIsStillLongAgo() =>
        Assert.True(new Clock().GetSteadyTime() - default(DateTimeOffset) > TimeSpan.FromDays(365));

    private sealed class Clock : TimeProvider
    {
        public DateTimeOffset Now { get; set; } = new(2026, 10, 1, 12, 0, 0, TimeSpan.Zero);

        public long Milliseconds { get; set; }

        public override long TimestampFrequency => 1000;

        public override DateTimeOffset GetUtcNow() => Now;

        public override long GetTimestamp() => Milliseconds;
    }
}
