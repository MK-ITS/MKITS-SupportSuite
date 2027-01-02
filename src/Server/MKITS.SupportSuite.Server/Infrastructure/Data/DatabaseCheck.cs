// SPDX-License-Identifier: AGPL-3.0-only
// Copyright (C) MK-ITSolutions and contributors

using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore;
using MKITS.SupportSuite.Server.Features.Notifications;

namespace MKITS.SupportSuite.Server.Infrastructure.Data;

/// <summary>
/// Reads through the database once a day (<c>PRAGMA quick_check</c>). A damaged file – a failing disk, a power failure on
/// storage that lies about writing – often goes unnoticed for weeks, until every backup that is still kept holds the
/// damage too. The Admins get an e-mail every day until it is repaired.
/// </summary>
public sealed partial class DatabaseCheck(
    IDbContextFactory<MkitsDbContext> dbFactory,
    IAdminNotificationOutbox outbox,
    TimeProvider timeProvider,
    ILogger<DatabaseCheck> logger) : BackgroundService
{
    internal static readonly TimeSpan Interval = TimeSpan.FromDays(1);

    /// <summary>Not at the start, when everything reconnects; still on the day of a restart.</summary>
    internal static readonly TimeSpan FirstDelay = TimeSpan.FromMinutes(15);

    /// <summary>One check; returns whether the database is sound.</summary>
    internal async Task<bool> CheckAsync(CancellationToken cancellationToken)
    {
        if (await FindProblemAsync(cancellationToken).ConfigureAwait(false) is not { } problem)
        {
            return true;
        }

        LogDamaged(logger, problem);
        outbox.Enqueue(AdminNotification.DatabaseDamaged(problem));
        return false;
    }

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        await Task.Delay(FirstDelay, timeProvider, stoppingToken).ConfigureAwait(false);
        using var timer = new PeriodicTimer(Interval, timeProvider);
        do
        {
            try
            {
                await CheckAsync(stoppingToken).ConfigureAwait(false);
            }
            catch (Exception ex) when (ex is not OperationCanceledException || !stoppingToken.IsCancellationRequested)
            {
                LogCheckFailed(logger, ex); // e.g. busy: tomorrow
            }
        }
        while (await timer.WaitForNextTickAsync(stoppingToken).ConfigureAwait(false));
    }

    private async Task<string?> FindProblemAsync(CancellationToken cancellationToken)
    {
        await using var db = await dbFactory.CreateDbContextAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            await db.Database.OpenConnectionAsync(cancellationToken).ConfigureAwait(false);
            await using var command = db.Database.GetDbConnection().CreateCommand();
            command.CommandText = "PRAGMA quick_check(1);";
            var result = await command.ExecuteScalarAsync(cancellationToken).ConfigureAwait(false) as string ?? "no answer";
            return result == "ok" ? null : result.ReplaceLineEndings(" ");
        }
        catch (SqliteException ex) when (ex.SqliteErrorCode is SqliteInputOutputError or SqliteCorrupt or SqliteNotADatabase)
        {
            return ex.Message;
        }
    }

    private const int SqliteInputOutputError = 10; // the disk itself refuses to read
    private const int SqliteCorrupt = 11;
    private const int SqliteNotADatabase = 26;

    [LoggerMessage(Level = LogLevel.Critical, Message = "The database is damaged ({Problem}). Keep the older backups, check the disk and restore the last good one (mkits-restore.sh, installation guide section 10)")]
    private static partial void LogDamaged(ILogger logger, string problem);

    [LoggerMessage(Level = LogLevel.Error, Message = "The daily check of the database failed")]
    private static partial void LogCheckFailed(ILogger logger, Exception exception);
}
