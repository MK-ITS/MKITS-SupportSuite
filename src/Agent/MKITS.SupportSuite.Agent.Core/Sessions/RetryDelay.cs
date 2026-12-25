// SPDX-License-Identifier: AGPL-3.0-only
// Copyright (C) MK-ITSolutions and contributors

using System.Security.Cryptography;

namespace MKITS.SupportSuite.Agent.Core.Sessions;

/// <summary>
/// Spreads retries ("equal jitter"): a wait of <c>d</c> becomes a random time between <c>d/2</c> and <c>d</c>. When the
/// server restarts (an update), every agent loses its connection at the same moment; with fixed delays they would all
/// come back in the same second – and again after every doubling – and an office behind one NAT address would run into
/// the server's connection limit together (<c>Mkits:RateLimits:ConnectionsPerMinute</c>, nginx). Never longer than the
/// nominal delay, so a reconnect is never slower than before.
/// </summary>
public static class RetryDelay
{
    public static TimeSpan Jitter(TimeSpan nominal)
    {
        if (nominal <= TimeSpan.Zero)
        {
            return TimeSpan.Zero;
        }

        var halfMilliseconds = (int)Math.Min(nominal.TotalMilliseconds / 2, int.MaxValue - 1);
        return nominal - TimeSpan.FromMilliseconds(RandomNumberGenerator.GetInt32(halfMilliseconds + 1));
    }
}
