// SPDX-License-Identifier: AGPL-3.0-only
// Copyright (C) MK-ITSolutions and contributors

using MKITS.SupportSuite.Agent.Core.Sessions;

namespace MKITS.SupportSuite.Agent.Core.Tests;

public sealed class RetryDelayTests
{
    [Fact]
    public void Jitter_StaysWithinTheSecondHalf_AndSpreads()
    {
        var nominal = TimeSpan.FromSeconds(8);
        var samples = Enumerable.Range(0, 500).Select(_ => RetryDelay.Jitter(nominal)).ToList();

        Assert.All(samples, d => Assert.InRange(d, nominal / 2, nominal));
        // Agents that lost the server together must not come back together: the waits differ.
        Assert.True(samples.Distinct().Count() > 100);
        Assert.Contains(samples, d => d < nominal * 0.6);
        Assert.Contains(samples, d => d > nominal * 0.9);
    }

    [Fact]
    public void Jitter_OfLongIntervals_DoesNotOverflow()
    {
        foreach (var nominal in new[] { TimeSpan.FromHours(1), TimeSpan.FromDays(60), TimeSpan.MaxValue })
        {
            var samples = Enumerable.Range(0, 200).Select(_ => RetryDelay.Jitter(nominal)).ToList();

            Assert.All(samples, d => Assert.InRange(d, nominal / 2, nominal));
            Assert.Contains(samples, d => d < nominal * 0.6); // the whole lower half is used, also for very long waits
        }
    }

    [Fact]
    public void Jitter_OfNothing_IsNothing()
    {
        Assert.Equal(TimeSpan.Zero, RetryDelay.Jitter(TimeSpan.Zero));
        Assert.Equal(TimeSpan.Zero, RetryDelay.Jitter(TimeSpan.FromSeconds(-1)));
    }
}
