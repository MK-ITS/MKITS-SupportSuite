// SPDX-License-Identifier: AGPL-3.0-only
// Copyright (C) MK-ITSolutions and contributors

namespace MKITS.SupportSuite.Viewer.Core.Input;

/// <summary>
/// Turns wheel deltas in notches (1.0 = one click of an ordinary mouse wheel; the sign is kept) into whole notches for
/// <c>PointerEvent.wheel_x/wheel_y</c> – the same rules as the browser viewer's <c>wheel.ts</c>. A wheel with clicks
/// sends a notch per event. A touchpad sends a stream of tiny deltas, and counting each as a notch scrolled the remote
/// screen many times faster than the gesture: those are summed up and sent as a notch per notch's worth of movement.
/// The first event of a gesture (after a pause or a change of direction) always scrolls one notch, so a small flick or
/// a slowly turned high-resolution wheel is not swallowed.
/// </summary>
public sealed class WheelAccumulator(TimeProvider? timeProvider = null)
{
    /// <summary>A pause longer than this starts a new gesture.</summary>
    public static readonly TimeSpan GestureGap = TimeSpan.FromMilliseconds(250);

    /// <summary>Deltas from this many notches on come from a wheel with clicks and are sent as they are.</summary>
    private const double NotchLike = 0.5;

    private readonly TimeProvider _time = timeProvider ?? TimeProvider.System;
    private double _sum;
    private int _direction;
    private long _last;

    public int Take(double delta)
    {
        if (delta == 0 || double.IsNaN(delta))
        {
            return 0;
        }

        if (Math.Abs(delta) >= NotchLike)
        {
            _direction = 0; // a click of a wheel ends any touchpad gesture
            _sum = 0;
            return InputMapping.WheelNotches(delta);
        }

        var now = _time.GetTimestamp();
        var direction = Math.Sign(delta);
        var fresh = direction != _direction || _time.GetElapsedTime(_last, now) > GestureGap;
        _direction = direction;
        _last = now;
        if (fresh)
        {
            _sum = 0;
            return direction;
        }

        _sum += delta;
        var notches = (int)Math.Truncate(_sum);
        _sum -= notches;
        return notches;
    }
}
