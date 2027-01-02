// SPDX-License-Identifier: AGPL-3.0-only
// Copyright (C) MK-ITSolutions and contributors

using System.Globalization;
using System.Threading.Channels;
using Microsoft.AspNetCore.Identity;
using Microsoft.Extensions.Localization;
using Microsoft.Extensions.Options;
using MKITS.SupportSuite.Common.Timing;
using MKITS.SupportSuite.Server.Features.Identity;
using MKITS.SupportSuite.Server.Features.IpBans;

namespace MKITS.SupportSuite.Server.Features.Notifications;

/// <summary>
/// A notification for all active Admins. Subject and body are resource keys, formatted with
/// <see cref="Arguments"/> in each recipient's UI language. <see cref="Limited"/> notifications count toward
/// <see cref="SmtpOptions.MaxNotificationsPerHour"/>: only those an attacker can cause at will (IP bans). The others are
/// rare by design – once per release, per damaged spot, per day, per 10 minutes – and always sent: an attack that bans
/// many addresses must not use up the quota and suppress the e-mail about a tampered audit log.
/// </summary>
public sealed record AdminNotification(string SubjectKey, string BodyKey, IReadOnlyList<string> Arguments, bool Limited = false)
{
    internal const string IpBannedBody = "Mail_IpBanned_Body";

    public static AdminNotification IpBanned(string network, string reason, DateTimeOffset? expiresAt) => new(
        "Mail_IpBanned_Subject",
        IpBannedBody,
        [network, reason, expiresAt?.ToString("u", CultureInfo.InvariantCulture) ?? "∞"],
        Limited: true);

    public static AdminNotification DeviceAwaitingApproval(string deviceName, string groupName, int waiting) => new(
        "Mail_DeviceAwaitingApproval_Subject",
        "Mail_DeviceAwaitingApproval_Body",
        [deviceName, groupName, waiting.ToString(CultureInfo.InvariantCulture)]);

    public static AdminNotification ServerUpdateAvailable(string latest, string current, string releasePage) => new(
        "Mail_ServerUpdate_Subject",
        "Mail_ServerUpdate_Body",
        [latest, current, releasePage]);

    public static AdminNotification CertificateExpiring(string host, string notAfter, string daysLeft) => new(
        "Mail_CertificateExpiring_Subject",
        "Mail_CertificateExpiring_Body",
        [host, notAfter, daysLeft]);

    public static AdminNotification ClockJumped(string before, string now) => new(
        "Mail_ClockJumped_Subject",
        "Mail_ClockJumped_Body",
        [before, now]);

    public static AdminNotification DatabaseDamaged(string problem) => new(
        "Mail_DatabaseDamaged_Subject",
        "Mail_DatabaseDamaged_Body",
        [problem]);

    public static AdminNotification ClockWrong(string serverTime, string realTime) => new(
        "Mail_ClockWrong_Subject",
        "Mail_ClockWrong_Body",
        [serverTime, realTime]);

    public static AdminNotification AdminRecovered(string userName) => new(
        "Mail_AdminRecovered_Subject",
        "Mail_AdminRecovered_Body",
        [userName]);

    public static AdminNotification DiskSpaceLow(string freeMegabytes, string minimumMegabytes) => new(
        "Mail_DiskSpaceLow_Subject",
        "Mail_DiskSpaceLow_Body",
        [freeMegabytes, minimumMegabytes]);

    public static AdminNotification AuditIntegrityFailed(long? firstInvalidId) => new(
        "Mail_AuditIntegrityFailed_Subject",
        "Mail_AuditIntegrityFailed_Body",
        [firstInvalidId?.ToString(CultureInfo.InvariantCulture) ?? "?"]);
}

/// <summary>Non-blocking hand-over of notifications; delivery happens in the background.</summary>
public interface IAdminNotificationOutbox
{
    void Enqueue(AdminNotification notification);
}

/// <summary>
/// Bounded in-memory queues; when one is full its oldest notifications are dropped (never blocks callers).
/// <see cref="AdminNotification.Limited"/> notifications have a queue of their own: a flood of IP bans while the mail
/// server is slow must not push a queued rare notification (a tampered audit log, reported once) out of the queue.
/// The rare ones are delivered first.
/// </summary>
public sealed class AdminNotificationOutbox : IAdminNotificationOutbox
{
    private readonly Channel<AdminNotification> _rare = Channel.CreateBounded<AdminNotification>(
        new BoundedChannelOptions(100) { FullMode = BoundedChannelFullMode.DropOldest, SingleReader = true });

    private readonly Channel<AdminNotification> _limited = Channel.CreateBounded<AdminNotification>(
        new BoundedChannelOptions(500) { FullMode = BoundedChannelFullMode.DropOldest, SingleReader = true });

    public void Enqueue(AdminNotification notification)
    {
        ArgumentNullException.ThrowIfNull(notification);
        (notification.Limited ? _limited : _rare).Writer.TryWrite(notification);
    }

    /// <summary>The next notification, rare ones first; <see langword="false"/> when both queues are empty.</summary>
    public bool TryDequeue([System.Diagnostics.CodeAnalysis.NotNullWhen(true)] out AdminNotification? notification) =>
        _rare.Reader.TryRead(out notification) || _limited.Reader.TryRead(out notification);

    /// <summary>Waits until either queue has a notification.</summary>
    public async Task WaitAsync(CancellationToken cancellationToken)
    {
        using var waiting = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        var rare = _rare.Reader.WaitToReadAsync(waiting.Token).AsTask();
        var limited = _limited.Reader.WaitToReadAsync(waiting.Token).AsTask();
        await Task.WhenAny(rare, limited).ConfigureAwait(false);
        await waiting.CancelAsync().ConfigureAwait(false); // the other wait is not needed any more
        cancellationToken.ThrowIfCancellationRequested();
    }
}

/// <summary>
/// Delivers queued notifications to every active Admin with an e-mail address, localized per recipient. E-mails of
/// <see cref="AdminNotification.Limited"/> notifications are limited to <see cref="SmtpOptions.MaxNotificationsPerHour"/>
/// per hour.
/// Does nothing (but drains the queue) while e-mail is not configured.
/// </summary>
public sealed partial class AdminNotificationDispatcher(
    AdminNotificationOutbox queue,
    IServiceScopeFactory scopeFactory,
    IEmailSender emailSender,
    IStringLocalizer<SharedResource> localizer,
    IOptionsMonitor<SmtpOptions> options,
    TimeProvider timeProvider,
    ILogger<AdminNotificationDispatcher> logger) : BackgroundService
{
    private readonly Queue<DateTimeOffset> _sent = new();

    /// <summary>
    /// Waits before the second and third attempt to reach one Admin. Several notifications (an integrity failure, a new
    /// release) are reported only once, so a mail server that is down for a moment must not swallow them.
    /// </summary>
    internal IReadOnlyList<TimeSpan> RetryDelays { get; set; } = [TimeSpan.FromSeconds(30), TimeSpan.FromMinutes(2)];

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        while (!stoppingToken.IsCancellationRequested)
        {
            if (!queue.TryDequeue(out var notification))
            {
                await queue.WaitAsync(stoppingToken).ConfigureAwait(false);
                continue;
            }

            if (!options.CurrentValue.IsConfigured)
            {
                continue;
            }

            try
            {
                await DeliverAsync(notification, stoppingToken).ConfigureAwait(false);
            }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                // A broken mail server must never affect the server itself.
                LogDeliveryFailed(logger, notification.SubjectKey, ex);
            }
        }
    }

    internal async Task DeliverAsync(AdminNotification notification, CancellationToken cancellationToken)
    {
        await using var scope = scopeFactory.CreateAsyncScope();
        var userManager = scope.ServiceProvider.GetRequiredService<UserManager<MkitsUser>>();
        var admins = await userManager.GetUsersInRoleAsync(Roles.Admin).ConfigureAwait(false);

        foreach (var admin in admins.Where(a => !a.IsDisabled && !string.IsNullOrWhiteSpace(a.Email)))
        {
            if (notification.Limited && !TryTakeQuota())
            {
                LogThrottled(logger, notification.SubjectKey);
                return;
            }

            // Each Admin on their own: one bad address or full mailbox must not keep the others from hearing about it.
            await SendWithRetriesAsync(Render(notification, admin), notification.SubjectKey, cancellationToken).ConfigureAwait(false);
        }
    }

    private async Task SendWithRetriesAsync(EmailMessage message, string notification, CancellationToken cancellationToken)
    {
        for (var attempt = 0; ; attempt++)
        {
            try
            {
                await emailSender.SendAsync(message, cancellationToken).ConfigureAwait(false);
                return;
            }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                if (attempt >= RetryDelays.Count)
                {
                    LogDeliveryFailed(logger, notification, ex);
                    return;
                }

                LogDeliveryRetrying(logger, notification, attempt + 1, ex.GetType().Name);
                await Task.Delay(RetryDelays[attempt], timeProvider, cancellationToken).ConfigureAwait(false);
            }
        }
    }

    /// <summary>Formats subject and body in the admin's UI language (English if none is set).</summary>
    internal EmailMessage Render(AdminNotification notification, MkitsUser admin)
    {
        var previous = CultureInfo.CurrentUICulture;
        try
        {
            CultureInfo.CurrentUICulture = CultureInfo.GetCultureInfo(CultureCookie.IsSupported(admin.UiCulture) ? admin.UiCulture! : "en");
            var args = notification.Arguments
                .Select(object (string argument) => notification.BodyKey == AdminNotification.IpBannedBody ? IpBanReasons.Describe(argument, localizer) : argument)
                .ToArray();
            return new EmailMessage(admin.Email!, localizer[notification.SubjectKey, args], localizer[notification.BodyKey, args]);
        }
        finally
        {
            CultureInfo.CurrentUICulture = previous;
        }
    }

    private bool TryTakeQuota()
    {
        var now = timeProvider.GetSteadyTime();
        while (_sent.Count > 0 && _sent.Peek() <= now - TimeSpan.FromHours(1))
        {
            _sent.Dequeue();
        }

        if (_sent.Count >= options.CurrentValue.MaxNotificationsPerHour)
        {
            return false;
        }

        _sent.Enqueue(now);
        return true;
    }

    [LoggerMessage(Level = LogLevel.Warning, Message = "Sending notification {Notification} failed (attempt {Attempt}, {Error}); trying again")]
    private static partial void LogDeliveryRetrying(ILogger logger, string notification, int attempt, string error);

    [LoggerMessage(Level = LogLevel.Error, Message = "Sending notification {Notification} failed")]
    private static partial void LogDeliveryFailed(ILogger logger, string notification, Exception exception);

    [LoggerMessage(Level = LogLevel.Warning, Message = "Notification {Notification} dropped: hourly e-mail limit reached")]
    private static partial void LogThrottled(ILogger logger, string notification);
}
