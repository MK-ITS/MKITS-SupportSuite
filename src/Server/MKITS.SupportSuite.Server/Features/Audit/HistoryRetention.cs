// SPDX-License-Identifier: AGPL-3.0-only
// Copyright (C) MK-ITSolutions and contributors

using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Options;
using MKITS.SupportSuite.Server.Features.Sessions;
using MKITS.SupportSuite.Server.Infrastructure.Data;

namespace MKITS.SupportSuite.Server.Features.Audit;

/// <summary>How long the server keeps its history (<c>Mkits:History</c>).</summary>
public sealed class HistoryOptions
{
    public const string SectionName = "Mkits:History";

    /// <summary>
    /// Days after which audit entries, ended sessions and expired or lifted IP bans are deleted; <c>0</c> keeps them
    /// forever. They hold IP addresses and names (personal data), and failed attempts of attackers would otherwise grow the
    /// database without bound. Recordings have their own period (<c>Mkits:Recording:RetentionDays</c>).
    /// </summary>
    public int RetentionDays { get; set; } = 90;
}

public sealed class HistoryOptionsValidator : IValidateOptions<HistoryOptions>
{
    public ValidateOptionsResult Validate(string? name, HistoryOptions options)
    {
        ArgumentNullException.ThrowIfNull(options);
        return options.RetentionDays is < 0 or > 36500
            ? ValidateOptionsResult.Fail("Mkits:History:RetentionDays must be between 0 (keep forever) and 36500.")
            : ValidateOptionsResult.Success;
    }
}

/// <summary>
/// Deletes history older than <see cref="HistoryOptions.RetentionDays"/> once an hour: audit entries (the deletion itself
/// is recorded in the chain, <see cref="IAuditLog.PurgeBeforeAsync"/>), ended sessions without a recording, and IP bans
/// that expired or were lifted before then. A failing pass is logged and retried next time.
/// </summary>
public sealed partial class HistoryRetention(
    IDbContextFactory<MkitsDbContext> dbFactory,
    IAuditLog auditLog,
    IOptionsMonitor<HistoryOptions> options,
    TimeProvider timeProvider,
    ILogger<HistoryRetention> logger) : BackgroundService
{
    private static readonly TimeSpan Interval = TimeSpan.FromHours(1);

    /// <summary>One pass. Returns the numbers of deleted audit entries, sessions and IP bans.</summary>
    public async Task<(int AuditEntries, int Sessions, int IpBans)> DeleteExpiredAsync(CancellationToken cancellationToken)
    {
        var days = options.CurrentValue.RetentionDays;
        if (days == 0)
        {
            return (0, 0, 0);
        }

        var cutoff = timeProvider.GetUtcNow().AddDays(-days);
        int sessions;
        int ipBans;
        await using (var db = await dbFactory.CreateDbContextAsync(cancellationToken).ConfigureAwait(false))
        {
            // A session with a recording stays as long as the recording (it names the session).
            sessions = await db.Sessions
                .Where(s => s.Status == SessionStatus.Ended && s.EndedAt != null && s.EndedAt < cutoff)
                .Where(s => !db.Recordings.Any(r => r.SessionId == s.Id))
                .ExecuteDeleteAsync(cancellationToken).ConfigureAwait(false);
            ipBans = await db.IpBans
                .Where(b => (b.LiftedAt != null && b.LiftedAt < cutoff) || (b.LiftedAt == null && b.ExpiresAt != null && b.ExpiresAt < cutoff))
                .ExecuteDeleteAsync(cancellationToken).ConfigureAwait(false);
        }

        var auditEntries = await auditLog.PurgeBeforeAsync(cutoff, cancellationToken).ConfigureAwait(false);
        if (auditEntries + sessions + ipBans > 0)
        {
            LogDeleted(logger, auditEntries, sessions, ipBans, days);
        }

        return (auditEntries, sessions, ipBans);
    }

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        using var timer = new PeriodicTimer(Interval, timeProvider);
        do
        {
            try
            {
                await DeleteExpiredAsync(stoppingToken).ConfigureAwait(false);
            }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                LogPassFailed(logger, ex); // e.g. the database is busy: next hour
            }
        }
        while (await timer.WaitForNextTickAsync(stoppingToken).ConfigureAwait(false));
    }

    [LoggerMessage(Level = LogLevel.Information, Message = "Deleted history older than {Days} days: {AuditEntries} audit entries, {Sessions} sessions, {IpBans} IP bans")]
    private static partial void LogDeleted(ILogger logger, int auditEntries, int sessions, int ipBans, int days);

    [LoggerMessage(Level = LogLevel.Warning, Message = "Deleting old history failed; retrying in an hour")]
    private static partial void LogPassFailed(ILogger logger, Exception exception);
}
