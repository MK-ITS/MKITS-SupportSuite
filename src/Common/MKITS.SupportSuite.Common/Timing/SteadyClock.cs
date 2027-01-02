// SPDX-License-Identifier: AGPL-3.0-only
// Copyright (C) MK-ITSolutions and contributors

namespace MKITS.SupportSuite.Common.Timing;

/// <summary>
/// The clock for "how long ago" and "not before" within one process. The computer's own clock may be corrected at any
/// moment (time synchronization after the start, a user, a virtual machine that was paused): measured with that one, a
/// correction by two minutes forward made every connection look dead, and one hour back froze the picture for an hour.
/// </summary>
public static class SteadyClock
{
    /// <summary>
    /// Not 0: "the last time was <c>default</c>" has to be long ago, also right after the computer started.
    /// </summary>
    private static readonly DateTimeOffset Origin = new(2000, 1, 1, 0, 0, 0, TimeSpan.Zero);

    /// <summary>
    /// A time that only goes forward, at its own speed, whatever happens to the computer's clock. Only differences mean
    /// anything: never store it, show it or send it, and never compare it with <see cref="TimeProvider.GetUtcNow"/>.
    /// </summary>
    public static DateTimeOffset GetSteadyTime(this TimeProvider timeProvider)
    {
        ArgumentNullException.ThrowIfNull(timeProvider);
        return Origin + timeProvider.GetElapsedTime(0);
    }
}
