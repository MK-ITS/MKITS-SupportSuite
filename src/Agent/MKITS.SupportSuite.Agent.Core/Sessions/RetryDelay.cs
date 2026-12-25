// SPDX-License-Identifier: AGPL-3.0-only
// Copyright (C) MK-ITSolutions and contributors

using System.Buffers.Binary;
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

        // 64-bit ticks, so the whole lower half is available for every TimeSpan; the modulo bias of a 64-bit random value
        // is negligible for spreading retries.
        var half = (ulong)(nominal.Ticks / 2);
        Span<byte> random = stackalloc byte[sizeof(ulong)];
        RandomNumberGenerator.Fill(random);
        var offset = BinaryPrimitives.ReadUInt64LittleEndian(random) % (half + 1);
        return nominal - TimeSpan.FromTicks((long)offset);
    }
}
