// SPDX-License-Identifier: AGPL-3.0-only
// Copyright (C) MK-ITSolutions and contributors

using MKITS.SupportSuite.Viewer.Core.Input;

namespace MKITS.SupportSuite.Viewer.Core.Tests;

public sealed class WheelAccumulatorTests
{
    private readonly ManualTime _time = new();

    [Fact]
    public void Take_WheelWithClicks_SendsANotchPerClick()
    {
        var wheel = new WheelAccumulator(_time);

        Assert.Equal(1, wheel.Take(1));
        Assert.Equal(1, wheel.Take(1));
        Assert.Equal(-2, wheel.Take(-2));
        Assert.Equal(100, wheel.Take(1e9));
        Assert.Equal(0, wheel.Take(double.NaN));
        Assert.Equal(0, wheel.Take(0));
    }

    [Fact]
    public void Take_TouchpadStream_ScrollsByDistanceNotByEventCount()
    {
        var wheel = new WheelAccumulator(_time);
        var notches = 0;
        for (var i = 0; i < 60; i++)
        {
            notches += wheel.Take(0.04); // 60 tiny deltas, 2.4 notches in all – each counted as a notch it was 60
            _time.Advance(TimeSpan.FromMilliseconds(16));
        }

        Assert.InRange(notches, 2, 4);
    }

    [Fact]
    public void Take_FirstEventOfAGesture_AlwaysScrolls()
    {
        var wheel = new WheelAccumulator(_time);

        Assert.Equal(1, wheel.Take(0.04));
        Assert.Equal(0, wheel.Take(0.04));
        _time.Advance(WheelAccumulator.GestureGap + TimeSpan.FromMilliseconds(1));
        Assert.Equal(1, wheel.Take(0.04)); // after a pause
        Assert.Equal(-1, wheel.Take(-0.04)); // the other way round
    }

    /// <summary>A clock for <see cref="TimeProvider.GetTimestamp"/> that only moves when told to.</summary>
    private sealed class ManualTime : TimeProvider
    {
        private long _ticks = 1;

        public override long TimestampFrequency => TimeSpan.TicksPerSecond;

        public override long GetTimestamp() => _ticks;

        public void Advance(TimeSpan by) => _ticks += by.Ticks;
    }
}
