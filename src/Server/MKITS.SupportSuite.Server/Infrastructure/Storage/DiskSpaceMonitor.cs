// SPDX-License-Identifier: AGPL-3.0-only
// Copyright (C) MK-ITSolutions and contributors

using System.Globalization;
using MKITS.SupportSuite.Common.Timing;
using MKITS.SupportSuite.Server.Features.Notifications;

namespace MKITS.SupportSuite.Server.Infrastructure.Storage;

/// <summary>
/// Checks the free space of the data volume every 15 minutes. Below the minimum it logs a warning and e-mails the Admins –
/// at most once a day, so a volume that stays full does not flood the mailbox.
/// </summary>
public sealed partial class DiskSpaceMonitor(
    IDiskSpace diskSpace,
    IAdminNotificationOutbox outbox,
    TimeProvider timeProvider,
    ILogger<DiskSpaceMonitor> logger) : BackgroundService
{
    internal static readonly TimeSpan Interval = TimeSpan.FromMinutes(15);

    internal static readonly TimeSpan ReminderInterval = TimeSpan.FromDays(1);

    private DateTimeOffset? _lastWarning;

    /// <summary>One check; returns whether the Admins were warned.</summary>
    internal bool Check()
    {
        var status = diskSpace.Check();
        if (!status.IsLow)
        {
            return false;
        }

        var now = timeProvider.GetSteadyTime();
        if (_lastWarning is { } last && now - last < ReminderInterval)
        {
            return false;
        }

        _lastWarning = now;
        var freeMegabytes = status.AvailableBytes!.Value / (1024 * 1024);
        var minimumMegabytes = status.MinimumBytes / (1024 * 1024);
        LogLow(logger, freeMegabytes, minimumMegabytes);
        outbox.Enqueue(AdminNotification.DiskSpaceLow(
            freeMegabytes.ToString(CultureInfo.InvariantCulture), minimumMegabytes.ToString(CultureInfo.InvariantCulture)));
        return true;
    }

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        using var timer = new PeriodicTimer(Interval, timeProvider);
        do
        {
            Check();
        }
        while (await timer.WaitForNextTickAsync(stoppingToken).ConfigureAwait(false));
    }

    [LoggerMessage(Level = LogLevel.Warning, Message = "The data volume has only {FreeMegabytes} MB free (minimum {MinimumMegabytes} MB): recordings stop until space is freed")]
    private static partial void LogLow(ILogger logger, long freeMegabytes, long minimumMegabytes);
}
