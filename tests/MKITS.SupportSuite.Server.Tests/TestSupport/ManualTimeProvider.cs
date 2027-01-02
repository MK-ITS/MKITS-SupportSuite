// SPDX-License-Identifier: AGPL-3.0-only
// Copyright (C) MK-ITSolutions and contributors

namespace MKITS.SupportSuite.Server.Tests.TestSupport;

/// <summary>A clock that only moves when the test says so.</summary>
public sealed class ManualTimeProvider(DateTimeOffset start) : TimeProvider
{
    private DateTimeOffset _now = start;
    private TimeSpan _steady = TimeSpan.FromDays(1000);

    public ManualTimeProvider()
        : this(new DateTimeOffset(2026, 10, 1, 12, 0, 0, TimeSpan.Zero))
    {
    }

    public override DateTimeOffset GetUtcNow() => _now;

    public override long TimestampFrequency => TimeSpan.TicksPerSecond;

    public override long GetTimestamp() => _steady.Ticks;

    /// <summary>Time passes.</summary>
    public void Advance(TimeSpan delta)
    {
        _now += delta;
        _steady += delta;
    }

    /// <summary>Only the computer's clock is set: no time passes.</summary>
    public void SetClock(TimeSpan by) => _now += by;
}
