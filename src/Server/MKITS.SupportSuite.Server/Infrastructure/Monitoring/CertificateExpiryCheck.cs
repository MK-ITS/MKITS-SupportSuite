// SPDX-License-Identifier: AGPL-3.0-only
// Copyright (C) MK-ITSolutions and contributors

using System.Globalization;
using System.Net.Security;
using System.Net.Sockets;
using System.Security.Cryptography.X509Certificates;
using Microsoft.Extensions.Options;
using MKITS.SupportSuite.Server.Features.Notifications;
using MKITS.SupportSuite.Server.Infrastructure.Configuration;

namespace MKITS.SupportSuite.Server.Infrastructure.Monitoring;

/// <summary>Warning before the server's TLS certificate expires (configuration section <c>Mkits:CertificateCheck</c>).</summary>
public sealed class CertificateCheckOptions
{
    public const string SectionName = "Mkits:CertificateCheck";

    /// <summary>Warn the Admins this many days before the certificate expires; <c>0</c> turns the check off.</summary>
    public int WarnDays { get; set; } = 14;
}

public sealed class CertificateCheckOptionsValidator : IValidateOptions<CertificateCheckOptions>
{
    public ValidateOptionsResult Validate(string? name, CertificateCheckOptions options)
    {
        ArgumentNullException.ThrowIfNull(options);
        return options.WarnDays is < 0 or > 60
            ? ValidateOptionsResult.Fail("Mkits:CertificateCheck:WarnDays must be between 0 and 60.")
            : ValidateOptionsResult.Success;
    }
}

/// <summary>Reads the expiry date of the certificate a TLS server presents; <c>null</c> if it cannot be reached.</summary>
public interface IServerCertificateProbe
{
    Task<DateTimeOffset?> ReadExpiryAsync(string host, int port, CancellationToken cancellationToken);
}

/// <summary>Connects, takes part in the TLS handshake until the certificate is presented, and sends nothing else.</summary>
public sealed class TlsCertificateProbe : IServerCertificateProbe
{
    internal static readonly TimeSpan Timeout = TimeSpan.FromSeconds(10);

    public async Task<DateTimeOffset?> ReadExpiryAsync(string host, int port, CancellationToken cancellationToken)
    {
        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        deadline.CancelAfter(Timeout);
        DateTimeOffset? notAfter = null;
        try
        {
            using var tcp = new TcpClient();
            await tcp.ConnectAsync(host, port, deadline.Token).ConfigureAwait(false);
            var ssl = new SslStream(tcp.GetStream(), leaveInnerStreamOpen: false, (_, certificate, _, errors) =>
            {
                // Only the date is read; the normal validation still decides whether the handshake goes on.
                if (certificate is X509Certificate2 presented)
                {
                    notAfter = new DateTimeOffset(presented.NotAfter.ToUniversalTime(), TimeSpan.Zero);
                }

                return errors == SslPolicyErrors.None;
            });
            await using (ssl.ConfigureAwait(false))
            {
                await ssl.AuthenticateAsClientAsync(new SslClientAuthenticationOptions { TargetHost = host }, deadline.Token).ConfigureAwait(false);
            }
        }
        catch (Exception ex) when (ex is SocketException or IOException or System.Security.Authentication.AuthenticationException
            or OperationCanceledException && !cancellationToken.IsCancellationRequested)
        {
            // An expired certificate fails the handshake – but its date was read before.
        }

        return notAfter;
    }
}

/// <summary>
/// Checks the certificate of the public address once a day. Let's Encrypt no longer e-mails before a certificate
/// expires (since June 2025), and a renewal that fails silently (certbot timer, DNS, port 80 blocked) ends every agent
/// connection, viewer and login on the day it expires. Below <see cref="CertificateCheckOptions.WarnDays"/> the Admins
/// get an e-mail, once a day. The server reaches its own public address from inside the container; where that is not
/// possible (no hairpin NAT), the check stays silent apart from one log line.
/// </summary>
public sealed partial class CertificateExpiryCheck(
    IServerCertificateProbe probe,
    IOptionsMonitor<CertificateCheckOptions> options,
    IOptions<MkitsOptions> mkitsOptions,
    IAdminNotificationOutbox outbox,
    TimeProvider timeProvider,
    ILogger<CertificateExpiryCheck> logger) : BackgroundService
{
    internal static readonly TimeSpan Interval = TimeSpan.FromDays(1);

    internal static readonly TimeSpan FirstDelay = TimeSpan.FromMinutes(5);

    private bool _reportedUnreachable;

    /// <summary>One check; returns whether the Admins were warned.</summary>
    internal async Task<bool> CheckAsync(CancellationToken cancellationToken)
    {
        var warnDays = options.CurrentValue.WarnDays;
        if (warnDays == 0
            || !Uri.TryCreate(mkitsOptions.Value.PublicBaseUrl, UriKind.Absolute, out var publicUrl)
            || publicUrl.Scheme != Uri.UriSchemeHttps
            || publicUrl.IsLoopback)
        {
            return false;
        }

        if (await probe.ReadExpiryAsync(publicUrl.IdnHost, publicUrl.Port, cancellationToken).ConfigureAwait(false) is not { } notAfter)
        {
            if (!_reportedUnreachable)
            {
                _reportedUnreachable = true;
                LogUnreachable(logger, publicUrl.Host);
            }

            return false;
        }

        var left = notAfter - timeProvider.GetUtcNow();
        if (left >= TimeSpan.FromDays(warnDays))
        {
            return false;
        }

        var days = Math.Max(0, (int)Math.Floor(left.TotalDays));
        LogExpiring(logger, publicUrl.Host, notAfter, days);
        outbox.Enqueue(AdminNotification.CertificateExpiring(
            publicUrl.Host, notAfter.ToString("yyyy-MM-dd HH:mm 'UTC'", CultureInfo.InvariantCulture), days.ToString(CultureInfo.InvariantCulture)));
        return true;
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
                LogCheckFailed(logger, ex); // never stop the server for this
            }
        }
        while (await timer.WaitForNextTickAsync(stoppingToken).ConfigureAwait(false));
    }

    [LoggerMessage(Level = LogLevel.Warning, Message = "The TLS certificate of {Host} expires {NotAfter} ({Days} days left): check the automatic renewal")]
    private static partial void LogExpiring(ILogger logger, string host, DateTimeOffset notAfter, int days);

    [LoggerMessage(Level = LogLevel.Information, Message = "The certificate check cannot reach {Host} from inside the server; watch the certificate's expiry another way")]
    private static partial void LogUnreachable(ILogger logger, string host);

    [LoggerMessage(Level = LogLevel.Error, Message = "The certificate check failed")]
    private static partial void LogCheckFailed(ILogger logger, Exception exception);
}
