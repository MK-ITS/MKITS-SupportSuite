// SPDX-License-Identifier: AGPL-3.0-only
// Copyright (C) MK-ITSolutions and contributors

using System.Globalization;
using Microsoft.EntityFrameworkCore;
using MKITS.SupportSuite.Common.Timing;
using MKITS.SupportSuite.Server.Features.Notifications;
using MKITS.SupportSuite.Server.Infrastructure.Data;

namespace MKITS.SupportSuite.Server.Features.Audit;

/// <summary>
/// Keeps a wrong clock from deleting everything: a server that starts with a date in the future (empty clock battery, a
/// restored virtual machine, a typing error) would find every recording and the whole history expired, within seconds and
/// for good. When the date jumped ahead – against the last audit entry at the start, against the time that really passed
/// while running – deletions wait for <see cref="Hold"/>, and the Admins get an e-mail. If the date is right (the server
/// was switched off for a while), retention then goes on by itself; if it is wrong, there is a day to correct it.
/// </summary>
public sealed partial class RetentionGuard(
    IDbContextFactory<MkitsDbContext> dbFactory,
    IAuditLog auditLog,
    TimeProvider timeProvider,
    ILogger<RetentionGuard> logger,
    IAdminNotificationOutbox? notifications = null) : IDisposable
{
    /// <summary>How long deletions wait after the date jumped ahead.</summary>
    internal static readonly TimeSpan Hold = TimeSpan.FromDays(1);

    /// <summary>At the start: the time since the last audit entry that is taken for a server without much to do.</summary>
    internal static readonly TimeSpan MaxGapAtStart = TimeSpan.FromDays(7);

    /// <summary>While running: how far the clock may get ahead of the time that passed.</summary>
    internal static readonly TimeSpan MaxJump = TimeSpan.FromDays(1);

    /// <summary>Entries written while this start was already going on say nothing about the time before.</summary>
    private static readonly TimeSpan StartPeriod = TimeSpan.FromMinutes(10);

    private readonly SemaphoreSlim _gate = new(1, 1);
    private (DateTimeOffset Clock, DateTimeOffset Steady)? _last;

    /// <summary>Whether what looks expired may be deleted now.</summary>
    public async Task<bool> MayDeleteAsync(CancellationToken cancellationToken)
    {
        await _gate.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            var now = timeProvider.GetUtcNow();
            var steady = timeProvider.GetSteadyTime();
            var before = _last is { } last
                ? now - last.Clock - (steady - last.Steady) > MaxJump ? last.Clock : (DateTimeOffset?)null
                : await LastEntryBeforeAsync(now, cancellationToken).ConfigureAwait(false) is { } entry && now - entry > MaxGapAtStart ? entry : null;

            if (before is { } earlier)
            {
                // The entry is the durable start of the hold: a restart does not skip it.
                await auditLog.WriteAsync(new AuditEntry(
                    AuditEventTypes.ClockJumped, AuditActorType.System,
                    Details: new Dictionary<string, string?> { ["before"] = Text(earlier), ["now"] = Text(now) }), cancellationToken).ConfigureAwait(false);
                notifications?.Enqueue(AdminNotification.ClockJumped(Text(earlier), Text(now)));
                LogJumped(logger, Text(earlier), Text(now));
            }

            _last = (now, steady); // only now: if writing failed, the next pass sees the jump again
            return before is null && !await IsHeldAsync(now, cancellationToken).ConfigureAwait(false);
        }
        finally
        {
            _gate.Release();
        }
    }

    public void Dispose() => _gate.Dispose();

    private static string Text(DateTimeOffset time) => time.ToString("yyyy-MM-dd HH:mm 'UTC'", CultureInfo.InvariantCulture);

    /// <summary>A jump less than <see cref="Hold"/> ago. One in the future was corrected since.</summary>
    private async Task<bool> IsHeldAsync(DateTimeOffset now, CancellationToken cancellationToken)
    {
        var since = now - Hold;
        await using var db = await dbFactory.CreateDbContextAsync(cancellationToken).ConfigureAwait(false);
        return await db.AuditEvents.AsNoTracking()
            .AnyAsync(e => e.EventType == AuditEventTypes.ClockJumped && e.Timestamp > since && e.Timestamp <= now, cancellationToken).ConfigureAwait(false);
    }

    private async Task<DateTimeOffset?> LastEntryBeforeAsync(DateTimeOffset now, CancellationToken cancellationToken)
    {
        var start = now - StartPeriod;
        await using var db = await dbFactory.CreateDbContextAsync(cancellationToken).ConfigureAwait(false);
        var last = await db.AuditEvents.AsNoTracking()
            .Where(e => e.Timestamp < start)
            .OrderByDescending(e => e.Id)
            .Select(e => new { e.Timestamp })
            .FirstOrDefaultAsync(cancellationToken).ConfigureAwait(false);
        return last?.Timestamp;
    }

    [LoggerMessage(Level = LogLevel.Warning, Message = "The server's date jumped from {Before} to {Now}. Old recordings and history are kept for another day; if the date is wrong, correct it before then")]
    private static partial void LogJumped(ILogger logger, string before, string now);
}
