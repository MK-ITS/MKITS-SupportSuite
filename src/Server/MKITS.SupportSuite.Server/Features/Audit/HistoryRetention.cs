// SPDX-License-Identifier: AGPL-3.0-only
// Copyright (C) MK-ITSolutions and contributors

using System.Globalization;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Options;
using MKITS.SupportSuite.Common.Timing;
using MKITS.SupportSuite.Server.Features.Notifications;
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
/// Deletes history older than <see cref="HistoryOptions.RetentionDays"/>: ended sessions without a recording and IP bans
/// that expired or were lifted before then once an hour; audit entries once a day (the deletion itself is recorded in the
/// chain, <see cref="IAuditLog.PurgeBeforeAsync"/>). A failing pass is logged and retried next time.
/// <para>
/// Every audit pass first checks the integrity of the chain – also when nothing is ever deleted. If an entry was changed
/// or removed, the error is logged, the Admins are told by e-mail (once per damaged spot), and nothing is deleted from
/// the audit log for <see cref="EvidenceHold"/> – deleting would erase the evidence along with the old entries – so it
/// can be exported and investigated. Afterwards retention goes on: a damaged chain must not keep personal data forever.
/// </para>
/// </summary>
public sealed partial class HistoryRetention(
    IDbContextFactory<MkitsDbContext> dbFactory,
    IAuditLog auditLog,
    IOptionsMonitor<HistoryOptions> options,
    TimeProvider timeProvider,
    ILogger<HistoryRetention> logger,
    IAdminNotificationOutbox? notifications = null,
    RetentionGuard? guard = null) : BackgroundService
{
    private static readonly TimeSpan Interval = TimeSpan.FromHours(1);

    /// <summary>How often the audit chain is checked (and old entries deleted).</summary>
    internal static readonly TimeSpan AuditInterval = TimeSpan.FromDays(1);

    /// <summary>How long old audit entries are kept after damage was found, so the evidence can be secured.</summary>
    internal static readonly TimeSpan EvidenceHold = TimeSpan.FromDays(30);

    private const string FirstInvalidKey = "first_invalid_id";

    private DateTimeOffset? _lastAuditPass;

    /// <summary>One pass. Returns the numbers of deleted audit entries, sessions and IP bans.</summary>
    public async Task<(int AuditEntries, int Sessions, int IpBans)> DeleteExpiredAsync(CancellationToken cancellationToken)
    {
        var days = options.CurrentValue.RetentionDays;
        var now = timeProvider.GetUtcNow();
        var steadyNow = timeProvider.GetSteadyTime();
        var auditDue = _lastAuditPass is not { } last || steadyNow - last >= AuditInterval;
        var mayPurgeAudit = auditDue && await CheckIntegrityAsync(now, cancellationToken).ConfigureAwait(false);
        if (auditDue)
        {
            _lastAuditPass = steadyNow;
        }

        if (days == 0 || (guard is not null && !await guard.MayDeleteAsync(cancellationToken).ConfigureAwait(false)))
        {
            return (0, 0, 0);
        }

        var cutoff = now.AddDays(-days);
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

        var auditEntries = mayPurgeAudit ? await auditLog.PurgeBeforeAsync(cutoff, cancellationToken).ConfigureAwait(false) : 0;
        if (auditEntries + sessions + ipBans > 0)
        {
            LogDeleted(logger, auditEntries, sessions, ipBans, days);
        }

        return (auditEntries, sessions, ipBans);
    }

    /// <summary>
    /// Checks the audit chain and reports damage: logged every time; recorded in the audit log and e-mailed once per
    /// damaged spot. The audit record is the durable start of the evidence hold, so a restart neither repeats the e-mail
    /// nor restarts the hold. Returns whether old audit entries may be deleted: the chain is intact, or the hold is over.
    /// </summary>
    private async Task<bool> CheckIntegrityAsync(DateTimeOffset now, CancellationToken cancellationToken)
    {
        var result = await auditLog.VerifyAsync(cancellationToken).ConfigureAwait(false);
        if (result.IsValid)
        {
            return true;
        }

        var spot = result.FirstInvalidId?.ToString(CultureInfo.InvariantCulture) ?? "?";
        var found = await WhenReportedAsync(spot, cancellationToken).ConfigureAwait(false);
        if (found is null)
        {
            found = now;
            await auditLog.WriteAsync(new AuditEntry(
                AuditEventTypes.AuditIntegrityFailed, AuditActorType.System,
                Details: new Dictionary<string, string?>
                {
                    [FirstInvalidKey] = spot,
                    ["checked_entries"] = result.CheckedEntries.ToString(CultureInfo.InvariantCulture),
                }),
                cancellationToken).ConfigureAwait(false);
            notifications?.Enqueue(AdminNotification.AuditIntegrityFailed(result.FirstInvalidId));
        }

        var holdUntil = found.Value + EvidenceHold;
        LogChainDamaged(logger, result.FirstInvalidId, result.CheckedEntries, holdUntil);
        return now >= holdUntil;
    }

    /// <summary>When this damaged spot was first reported (its audit record), or <c>null</c>.</summary>
    private async Task<DateTimeOffset?> WhenReportedAsync(string spot, CancellationToken cancellationToken)
    {
        var marker = $"\"{FirstInvalidKey}\":\"{spot}\"";
        await using var db = await dbFactory.CreateDbContextAsync(cancellationToken).ConfigureAwait(false);
        var reports = await db.AuditEvents.AsNoTracking()
            .Where(e => e.EventType == AuditEventTypes.AuditIntegrityFailed && e.Details != null && e.Details.Contains(marker))
            .Select(e => e.Timestamp)
            .ToListAsync(cancellationToken).ConfigureAwait(false);
        return reports.Count == 0 ? null : reports.Min(); // DateTimeOffset cannot be ordered by SQLite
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

    [LoggerMessage(Level = LogLevel.Error, Message = "Audit log integrity check failed at entry {FirstInvalidId} ({CheckedEntries} entries checked): an entry was changed or removed. Old audit entries are kept until {HoldUntil} to secure the evidence")]
    private static partial void LogChainDamaged(ILogger logger, long? firstInvalidId, long checkedEntries, DateTimeOffset holdUntil);

    [LoggerMessage(Level = LogLevel.Warning, Message = "Deleting old history failed; retrying in an hour")]
    private static partial void LogPassFailed(ILogger logger, Exception exception);
}
