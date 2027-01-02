// SPDX-License-Identifier: AGPL-3.0-only
// Copyright (C) MK-ITSolutions and contributors

using System.Globalization;
using System.Net.Http.Headers;
using System.Text.Json;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Options;
using MKITS.SupportSuite.Common;
using MKITS.SupportSuite.Server.Features.Audit;
using MKITS.SupportSuite.Server.Features.Notifications;
using MKITS.SupportSuite.Server.Infrastructure.Data;

namespace MKITS.SupportSuite.Server.Features.ServerUpdates;

/// <summary>
/// Once a day, asks the release feed (<see cref="ServerUpdateOptions.ReleasesUrl"/>) for the latest release and e-mails
/// the Admins when it is newer than this server – once per release: the report is recorded in the audit log
/// (<see cref="AuditEventTypes.ServerUpdateAvailable"/>), so restarts do not repeat it. When the history retention has
/// deleted that record and the server still runs the older version, the e-mail comes again – deliberately, as a
/// reminder (by default every 90 days). The answer comes from the internet,
/// so only a plausible version is taken from it and the link in the e-mail is built here, not copied.
/// Network errors are logged and retried the next day.
/// <para>
/// The answer also says what time it is: if this server's clock is off by more than <see cref="ClockTolerance"/>, the
/// Admins get an e-mail, every day until it is right. Authenticator codes are refused then, and nobody gets in.
/// </para>
/// </summary>
public sealed partial class ServerUpdateCheck(
    IHttpClientFactory httpClients,
    IDbContextFactory<MkitsDbContext> dbFactory,
    IAuditLog auditLog,
    IOptionsMonitor<ServerUpdateOptions> options,
    TimeProvider timeProvider,
    ILogger<ServerUpdateCheck> logger,
    IAdminNotificationOutbox? notifications = null,
    string? currentVersion = null) : BackgroundService
{
    public const string HttpClientName = "mkits-server-updates";

    internal static readonly TimeSpan Interval = TimeSpan.FromDays(1);

    /// <summary>The first check waits a little after the start, so a restart loop does not hammer the feed.</summary>
    internal static readonly TimeSpan FirstDelay = TimeSpan.FromMinutes(10);

    /// <summary>Authenticator codes are accepted for about a minute before and after; the answer itself takes a moment.</summary>
    internal static readonly TimeSpan ClockTolerance = TimeSpan.FromSeconds(60);

    private const int MaxResponseBytes = 256 * 1024;
    private const string VersionKey = "version";

    private readonly ReleaseVersion? _current = ReleaseVersion.Parse(currentVersion ?? ProductInfo.Version);

    /// <summary>One check. Returns the newer release that was reported now, or <c>null</c>.</summary>
    public async Task<ReleaseVersion?> CheckAsync(CancellationToken cancellationToken)
    {
        var settings = options.CurrentValue;
        if (!settings.CheckForServerUpdates || _current is null)
        {
            return null;
        }

        var latest = await FetchLatestAsync(settings.ReleasesUrl, cancellationToken).ConfigureAwait(false);
        if (latest is null || latest.IsPreRelease || !latest.IsNewerThan(_current) || await AlreadyReportedAsync(latest, cancellationToken).ConfigureAwait(false))
        {
            return null;
        }

        var latestText = latest.ToString();
        var currentText = _current.ToString();
        await auditLog.WriteAsync(new AuditEntry(
            AuditEventTypes.ServerUpdateAvailable, AuditActorType.System,
            Details: new Dictionary<string, string?> { [VersionKey] = latestText, ["current"] = currentText }),
            cancellationToken).ConfigureAwait(false);
        notifications?.Enqueue(AdminNotification.ServerUpdateAvailable(latestText, currentText, ReleasePage(latest)));
        LogUpdateAvailable(logger, latestText, currentText);
        return latest;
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
            catch (HttpRequestException ex) when (ex.HttpRequestError == HttpRequestError.SecureConnectionError)
            {
                LogNotSecure(logger, ex, TimeText(timeProvider.GetUtcNow())); // far off, a clock makes every certificate invalid
            }
            catch (Exception ex) when (ex is not OperationCanceledException || !stoppingToken.IsCancellationRequested)
            {
                // Offline, blocked by a firewall, rate limited, a timeout: next day. Never stops the server.
                LogCheckFailed(logger, ex);
            }
        }
        while (await timer.WaitForNextTickAsync(stoppingToken).ConfigureAwait(false));
    }

    private async Task<ReleaseVersion?> FetchLatestAsync(string url, CancellationToken cancellationToken)
    {
        using var client = httpClients.CreateClient(HttpClientName);
        using var request = new HttpRequestMessage(HttpMethod.Get, url);
        request.Headers.UserAgent.Add(new ProductInfoHeaderValue(ProductInfo.Name, _current!.ToString())); // GitHub requires one
        request.Headers.Accept.Add(new MediaTypeWithQualityHeaderValue("application/vnd.github+json"));
        using var response = await client.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, cancellationToken).ConfigureAwait(false);
        CompareClock(response);
        if (!response.IsSuccessStatusCode)
        {
            LogFeedRefused(logger, (int)response.StatusCode);
            return null;
        }

        if (response.Content.Headers.ContentLength > MaxResponseBytes)
        {
            return null;
        }

        await using var body = await response.Content.ReadAsStreamAsync(cancellationToken).ConfigureAwait(false);
        using var limited = new MemoryStream();
        await CopyLimitedAsync(body, limited, cancellationToken).ConfigureAwait(false);
        limited.Position = 0;
        using var json = await JsonDocument.ParseAsync(limited, cancellationToken: cancellationToken).ConfigureAwait(false);
        var root = json.RootElement;
        if (root.ValueKind != JsonValueKind.Object
            || (root.TryGetProperty("draft", out var draft) && draft.ValueKind == JsonValueKind.True)
            || (root.TryGetProperty("prerelease", out var pre) && pre.ValueKind == JsonValueKind.True)
            || !root.TryGetProperty("tag_name", out var tag) || tag.ValueKind != JsonValueKind.String)
        {
            return null;
        }

        return ReleaseVersion.Parse(tag.GetString());
    }

    private void CompareClock(HttpResponseMessage response)
    {
        if (response.Headers.Date is not { } date)
        {
            return;
        }

        var now = timeProvider.GetUtcNow();
        var real = date + (response.Headers.Age ?? TimeSpan.Zero); // an answer from a cache
        if ((now - real).Duration() <= ClockTolerance)
        {
            return;
        }

        var (serverTime, realTime) = (TimeText(now), TimeText(real));
        LogClockWrong(logger, serverTime, realTime);
        notifications?.Enqueue(AdminNotification.ClockWrong(serverTime, realTime));
    }

    private static string TimeText(DateTimeOffset time) => time.ToUniversalTime().ToString("yyyy-MM-dd HH:mm:ss 'UTC'", CultureInfo.InvariantCulture);

    private static async Task CopyLimitedAsync(Stream source, Stream target, CancellationToken cancellationToken)
    {
        var buffer = new byte[16 * 1024];
        int read;
        while ((read = await source.ReadAsync(buffer, cancellationToken).ConfigureAwait(false)) > 0)
        {
            if (target.Length + read > MaxResponseBytes)
            {
                throw new IOException("The release feed answered with too much data.");
            }

            await target.WriteAsync(buffer.AsMemory(0, read), cancellationToken).ConfigureAwait(false);
        }
    }

    private async Task<bool> AlreadyReportedAsync(ReleaseVersion release, CancellationToken cancellationToken)
    {
        var marker = $"\"{VersionKey}\":\"{release}\"";
        await using var db = await dbFactory.CreateDbContextAsync(cancellationToken).ConfigureAwait(false);
        return await db.AuditEvents.AsNoTracking()
            .AnyAsync(e => e.EventType == AuditEventTypes.ServerUpdateAvailable && e.Details != null && e.Details.Contains(marker), cancellationToken)
            .ConfigureAwait(false);
    }

    /// <summary>The release page of the official repository – built here, never taken from the answer.</summary>
    private static string ReleasePage(ReleaseVersion release) => $"{ProductInfo.SourceCodeUrl}/releases/tag/v{release}";

    [LoggerMessage(Level = LogLevel.Information, Message = "A newer server release is available: {Latest} (running {Current})")]
    private static partial void LogUpdateAvailable(ILogger logger, string latest, string current);

    [LoggerMessage(Level = LogLevel.Warning, Message = "This server's clock is wrong: it says {ServerTime}, but it is {RealTime}. Authenticator codes are refused until it is corrected (time synchronization of the host)")]
    private static partial void LogClockWrong(ILogger logger, string serverTime, string realTime);

    [LoggerMessage(Level = LogLevel.Warning, Message = "Checking for a newer server release failed: the certificate could not be verified. Check this server's date and time ({Now}), or whether a proxy intercepts the connection")]
    private static partial void LogNotSecure(ILogger logger, Exception exception, string now);

    [LoggerMessage(Level = LogLevel.Information, Message = "The release feed answered with HTTP {Status}; trying again tomorrow")]
    private static partial void LogFeedRefused(ILogger logger, int status);

    [LoggerMessage(Level = LogLevel.Information, Message = "Checking for a newer server release failed; trying again tomorrow. Set Mkits:Updates:CheckForServerUpdates=false where the server must not reach the internet")]
    private static partial void LogCheckFailed(ILogger logger, Exception exception);
}
