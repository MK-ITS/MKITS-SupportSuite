// SPDX-License-Identifier: AGPL-3.0-only
// Copyright (C) MK-ITSolutions and contributors

namespace MKITS.SupportSuite.Agent.Core.Features;

/// <summary>
/// Fits the picture to a viewer's link by the time its acknowledgments take. On a slow link fewer frames are on the way –
/// each of them makes the next one later – and JPEG images get smaller. The shortest time is the link itself; whatever is
/// longer, the frames spent waiting or being transmitted. Not thread-safe.
/// </summary>
internal sealed class FramePacing
{
    public const int MaxFramesInFlight = 3;

    /// <summary>A frame that takes longer alone is too large, whatever the link.</summary>
    internal static readonly TimeSpan TooLarge = TimeSpan.FromMilliseconds(700);

    /// <summary>Below this, an image one step better still takes less than <see cref="TooLarge"/>: no swinging.</summary>
    private static readonly TimeSpan RoomForMore = TimeSpan.FromMilliseconds(450);

    /// <summary>A frame that takes longer waits behind others that should not have been sent.</summary>
    private static readonly TimeSpan TooLate = TimeSpan.FromSeconds(1);

    private static readonly TimeSpan LongWait = TimeSpan.FromMilliseconds(500);
    private static readonly TimeSpan NoticeableWait = TimeSpan.FromMilliseconds(300);
    private static readonly TimeSpan ShortWait = TimeSpan.FromMilliseconds(150);

    /// <summary>After the link was too slow once, so many frames in a row must be fast before more is tried.</summary>
    private const int FastFramesForMore = 5;

    private static readonly double[] Qualities = [1, 0.75, 0.55, 0.42];

    private readonly Queue<Mark> _onTheWay = new();
    private TimeSpan _shortest = TimeSpan.MaxValue;
    private int _reduction;
    private int _fastFrames;
    private bool _wasSlow;

    /// <summary>How many frames may be unacknowledged; one until the first acknowledgment shows what the link is like.</summary>
    public int FramesAllowed { get; private set; } = 1;

    /// <summary>How long the last frame took.</summary>
    public TimeSpan LastTook { get; private set; }

    /// <summary>The JPEG quality for this link.</summary>
    public int Quality(int wanted) => (int)Math.Round(wanted * Qualities[_reduction]);

    /// <param name="sequence">The frame's number.</param>
    /// <param name="now">When it is sent.</param>
    /// <param name="counts"><c>false</c> for an image that may take longer: nothing is learned from it.</param>
    public void Sending(ulong sequence, DateTimeOffset now, bool counts = true) =>
        _onTheWay.Enqueue(new Mark(sequence, now, _onTheWay.Count == 0, counts));

    /// <summary>The viewer has all frames up to <paramref name="sequence"/>.</summary>
    public void Acknowledged(ulong sequence, DateTimeOffset now)
    {
        Mark? last = null;
        while (_onTheWay.TryPeek(out var next) && next.Sequence <= sequence)
        {
            last = _onTheWay.Dequeue();
        }

        if (last is not { Counts: true } frame)
        {
            return;
        }

        var took = now > frame.SentAt ? now - frame.SentAt : TimeSpan.Zero; // the clock may have been set back
        LastTook = took;
        _shortest = took < _shortest ? took : _shortest;
        var waited = took - _shortest;
        if (frame.Alone && (took > TooLarge || waited > LongWait))
        {
            ReduceQuality();
        }

        if (took > TooLate || waited > NoticeableWait)
        {
            FramesAllowed = took > TooLate ? 1 : Math.Max(1, FramesAllowed - 1);
            _wasSlow = true;
            _fastFrames = 0;
        }
        else if (waited > ShortWait)
        {
            _fastFrames = 0;
        }
        else if (++_fastFrames >= (_wasSlow ? FastFramesForMore : 1))
        {
            _fastFrames = 0;
            FramesAllowed = Math.Min(MaxFramesInFlight, FramesAllowed + 1);
            if (took < RoomForMore)
            {
                _reduction = Math.Max(0, _reduction - 1);
            }
        }
    }

    /// <summary>No acknowledgment for very long: the frames on the way count as lost.</summary>
    public void Lost()
    {
        _onTheWay.Clear();
        _fastFrames = 0;
        FramesAllowed = 1;
        ReduceQuality();
    }

    private void ReduceQuality()
    {
        _wasSlow = true;
        _reduction = Math.Min(Qualities.Length - 1, _reduction + 1);
    }

    private readonly record struct Mark(ulong Sequence, DateTimeOffset SentAt, bool Alone, bool Counts);
}
