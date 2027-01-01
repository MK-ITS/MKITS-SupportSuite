// SPDX-License-Identifier: AGPL-3.0-only
// Copyright (C) MK-ITSolutions and contributors

namespace MKITS.SupportSuite.Common.Transport;

/// <summary>
/// How many bytes a sender may have on the way without an acknowledgment. Screen, input, files and terminals share one
/// connection, and everything waits behind what was sent before: a fixed window that suits a fast link (2 MiB for files)
/// put mouse clicks and pictures 16 seconds behind on one with 1 Mbit/s.
/// <para>
/// The window follows the time the acknowledgments take. The shortest one is the link itself; whatever is longer, data
/// spent waiting in a queue. The window grows while nothing waits and shrinks when the wait exceeds
/// <see cref="Queueing"/>. The link stays busy either way. Now and then the window closes for a moment to measure the
/// link again: its path may have changed, or somebody else has been using it ever since.
/// </para>
/// </summary>
public sealed class AdaptiveWindow
{
    /// <summary>How long data may wait on the way for others that were sent before it.</summary>
    public static readonly TimeSpan Queueing = TimeSpan.FromMilliseconds(300);

    /// <summary>The shortest time counts this long, then it is measured again.</summary>
    public static readonly TimeSpan MeasureInterval = TimeSpan.FromSeconds(30);

    private readonly Lock _gate = new();
    private readonly Queue<Mark> _onTheWay = new();
    private readonly long _minimum;
    private readonly long _maximum;
    private readonly TimeProvider _timeProvider;
    private long _size;
    private long _sent;
    private long _acknowledged;
    private TimeSpan? _shortest;
    private long _shortestAt;
    private bool _wasFull;

    /// <param name="minimum">Never less. Must cover what the receiver collects before it acknowledges.</param>
    /// <param name="start">Until something is known about the link.</param>
    /// <param name="maximum">Never more.</param>
    /// <param name="timeProvider">The clock.</param>
    public AdaptiveWindow(long minimum, long start, long maximum, TimeProvider? timeProvider = null)
    {
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(minimum);
        ArgumentOutOfRangeException.ThrowIfLessThan(start, minimum);
        ArgumentOutOfRangeException.ThrowIfLessThan(maximum, start);
        _minimum = minimum;
        _size = start;
        _maximum = maximum;
        _timeProvider = timeProvider ?? TimeProvider.System;
    }

    /// <summary>Most bytes that may be on the way now.</summary>
    public long Size
    {
        get
        {
            lock (_gate)
            {
                return MustMeasure() ? _minimum : _size;
            }
        }
    }

    /// <summary>Whether <paramref name="bytes"/> more may be sent now.</summary>
    public bool CanSend(long bytes)
    {
        lock (_gate)
        {
            return _sent + bytes - _acknowledged <= (MustMeasure() ? _minimum : _size);
        }
    }

    /// <summary>Right before <paramref name="bytes"/> are sent.</summary>
    public void Sending(long bytes)
    {
        lock (_gate)
        {
            _sent += bytes;
            _onTheWay.Enqueue(new Mark(_sent, _sent - _acknowledged, _timeProvider.GetTimestamp()));
        }
    }

    /// <summary>The receiver has <paramref name="total"/> bytes since the start; <c>false</c> if that is nothing new.</summary>
    public bool Acknowledge(ulong total)
    {
        lock (_gate)
        {
            var value = (long)Math.Min(total, (ulong)_sent); // more than was sent would open the window for good
            if (value <= _acknowledged)
            {
                return false;
            }

            var gained = value - _acknowledged;
            _acknowledged = value;
            Mark? last = null;
            while (_onTheWay.TryPeek(out var next) && next.Total <= value)
            {
                last = _onTheWay.Dequeue();
            }

            if (last is { } mark)
            {
                Adapt(mark, gained);
            }

            return true;
        }
    }

    private void Adapt(Mark mark, long gained)
    {
        var took = _timeProvider.GetElapsedTime(mark.SentAt);
        var measured = MustMeasure();
        if (_shortest is not { } shortest || took <= shortest || (measured && mark.Ahead <= _minimum))
        {
            _shortest = shortest = took;
            _shortestAt = _timeProvider.GetTimestamp();
        }

        if (measured)
        {
            return; // sent before the window closed for the measurement, or the measurement itself
        }

        var waited = took - shortest;
        if (waited > Queueing)
        {
            _wasFull = true;
            _size = Math.Clamp((long)(mark.Ahead * ((shortest + Queueing) / took)), _minimum, _size);
        }
        else if (waited < Queueing / 2 && mark.Ahead >= _size / 2)
        {
            // Fast at the start, then carefully: every attempt to go further makes the others wait for a moment.
            _size = Math.Min(_maximum, _size + (_wasFull ? gained / 8 : gained));
        }
    }

    private bool MustMeasure() => _shortest is not null && _timeProvider.GetElapsedTime(_shortestAt) > MeasureInterval;

    /// <param name="Total">Bytes sent since the start, including this message.</param>
    /// <param name="Ahead">Bytes that were unacknowledged then, including this message.</param>
    /// <param name="SentAt">Timestamp.</param>
    private readonly record struct Mark(long Total, long Ahead, long SentAt);
}
