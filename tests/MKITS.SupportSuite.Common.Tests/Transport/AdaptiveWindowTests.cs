// SPDX-License-Identifier: AGPL-3.0-only
// Copyright (C) MK-ITSolutions and contributors

using MKITS.SupportSuite.Common.Files;
using MKITS.SupportSuite.Common.Transport;

namespace MKITS.SupportSuite.Common.Tests.Transport;

/// <summary>The window of a file transfer on links of different speed (the same scenarios as in the browser viewer).</summary>
public sealed class AdaptiveWindowTests
{
    private const int Chunk = TransferFiles.SmallChunkSize;
    private const long Minimum = 2 * Chunk;
    private const long Start = 4 * Chunk;

    private readonly Clock _clock = new();

    [Theory]
    [InlineData(125_000, 40, 500)] // 1 Mbit/s
    [InlineData(250_000, 150, 500)]
    [InlineData(1_250_000, 30, 400)]
    [InlineData(12_500_000, 20, 300)]
    [InlineData(12_500_000, 150, 300)]
    public void Transfer_KeepsTheLinkBusy_AndNobodyWaitsLong(int bytesPerSecond, int roundTripMs, int limitMs)
    {
        var (longestWaitMs, used) = Transfer(bytesPerSecond, roundTripMs);

        Assert.InRange(longestWaitMs, 0, limitMs);
        Assert.InRange(used, 0.85, 1.01);
    }

    [Fact]
    public void Transfer_SomebodyElseFillsTheLinkForGood_MeasuresAgain()
    {
        // With the old measurement next to nothing would be sent per round trip.
        Assert.InRange(Transfer(1_250_000, 30, othersWaitMs: 600).Used, 0.6, 1.01);
    }

    [Fact]
    public void Size_StaysBetweenItsLimits()
    {
        var window = Create();
        Assert.Equal(Start, window.Size);

        ulong sent = 0;
        void Send(int tookMs)
        {
            var bytes = window.Size;
            sent += (ulong)bytes;
            window.Sending(bytes);
            _clock.Advance(tookMs);
            Assert.True(window.Acknowledge(sent));
        }

        for (var i = 0; i < 50; i++)
        {
            Send(1);
        }

        Assert.Equal(TransferFiles.AckWindow, window.Size);
        Send(10_000);
        Send(10_000);
        Assert.Equal(Minimum, window.Size);
        Assert.False(window.Acknowledge(1)); // older than what is known
        Assert.Equal(Minimum, window.Size);
    }

    [Fact]
    public void Measurement_ClosesTheWindow_OnlyUntilTheLinkAnswered()
    {
        var window = Create();
        window.Sending(Chunk);
        _clock.Advance(20);
        window.Acknowledge(Chunk);
        Assert.True(window.CanSend(Start));

        _clock.Advance((int)AdaptiveWindow.MeasureInterval.TotalMilliseconds + 1);
        Assert.True(window.CanSend(Minimum));
        Assert.False(window.CanSend(Minimum + 1));
        window.Sending(Chunk);
        _clock.Advance(400);
        window.Acknowledge(2 * Chunk);

        Assert.True(window.CanSend(Start));
    }

    [Fact]
    public void Acknowledge_MoreThanWasSent_DoesNotOpenTheWindow()
    {
        var window = Create();
        window.Sending(Chunk);

        Assert.True(window.Acknowledge(ulong.MaxValue));

        Assert.True(window.CanSend(window.Size));
        Assert.False(window.CanSend(window.Size + 1));
        Assert.Equal(Start, window.Size);
    }

    private AdaptiveWindow Create() => new(Minimum, Start, TransferFiles.AckWindow, _clock);

    /// <summary>Sends for two minutes over a link with one queue; the first five seconds do not count.</summary>
    private (double LongestWaitMs, double Used) Transfer(int bytesPerSecond, int roundTripMs, int othersWaitMs = 0)
    {
        const int End = 120_000;
        const int WarmUp = 5_000;
        var window = Create();
        var acks = new Queue<(double At, ulong Total, int Size)>();
        ulong sent = 0;
        double linkFreeAt = 0, longestWait = 0, delivered = 0;
        for (var now = 0; now < End; now++)
        {
            while (acks.TryPeek(out var ack) && ack.At <= now)
            {
                acks.Dequeue();
                window.Acknowledge(ack.Total);
                delivered += now >= WarmUp ? ack.Size : 0;
            }

            for (var size = NextChunk(window); window.CanSend(size); size = NextChunk(window))
            {
                sent += (ulong)size;
                window.Sending(size);
                linkFreeAt = Math.Max(linkFreeAt, now) + (size * 1000d / bytesPerSecond);

                // From the middle on somebody else keeps the link's queue filled.
                acks.Enqueue((linkFreeAt + roundTripMs + (now > End / 3 ? othersWaitMs : 0), sent, size));
            }

            if (now >= WarmUp)
            {
                longestWait = Math.Max(longestWait, linkFreeAt - now); // what a mouse click sent now would wait
            }

            _clock.Advance(1);
        }

        return (longestWait, delivered * 1000 / ((double)bytesPerSecond * (End - WarmUp)));
    }

    private static int NextChunk(AdaptiveWindow window) => OutgoingTransfer.ChunkFor(window.Size);

    private sealed class Clock : TimeProvider
    {
        private long _milliseconds;

        public override long TimestampFrequency => 1000;

        public override long GetTimestamp() => _milliseconds;

        public void Advance(int milliseconds) => _milliseconds += milliseconds;
    }
}
