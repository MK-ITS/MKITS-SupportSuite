// SPDX-License-Identifier: AGPL-3.0-only
// Copyright (C) MK-ITSolutions and contributors

using MailKit;
using MailKit.Net.Smtp;
using MailKit.Security;
using Microsoft.Extensions.Options;
using MimeKit;

namespace MKITS.SupportSuite.Server.Features.Notifications;

/// <summary>A plain-text e-mail.</summary>
public sealed record EmailMessage(string To, string Subject, string Body);

/// <summary>Sends e-mails. Replaced by a fake in tests.</summary>
public interface IEmailSender
{
    Task SendAsync(EmailMessage message, CancellationToken cancellationToken = default);
}

/// <summary>SMTP delivery via MailKit (supports STARTTLS and implicit TLS, unlike System.Net.Mail).</summary>
public sealed class MailKitEmailSender(IOptionsMonitor<SmtpOptions> options) : IEmailSender
{
    /// <summary>MimeKit's defaults accept an address without a domain, which no mail server delivers.</summary>
    private static readonly ParserOptions StrictAddresses = CreateStrictAddresses();

    public async Task SendAsync(EmailMessage message, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(message);

        var settings = options.CurrentValue;
        if (string.IsNullOrWhiteSpace(settings.Host) || string.IsNullOrWhiteSpace(settings.From))
        {
            throw new InvalidOperationException("E-mail is not configured (Mkits:Smtp:Host or Mkits:Smtp:From is empty).");
        }

        // A clear reason instead of MimeKit's parser exception (shown to the Admin by the test mail, logged otherwise).
        if (!MailboxAddress.TryParse(StrictAddresses, settings.From, out var from))
        {
            throw new InvalidOperationException("Mkits:Smtp:From is not a valid e-mail address.");
        }

        if (!MailboxAddress.TryParse(StrictAddresses, message.To, out var to))
        {
            throw new InvalidOperationException("The recipient is not a valid e-mail address.");
        }

        using var mime = new MimeMessage();
        mime.From.Add(from);
        mime.To.Add(to);
        mime.Subject = message.Subject;
        mime.Body = new TextPart("plain") { Text = message.Body };

        using var client = new SmtpClient();
        var security = settings.Security switch
        {
            SmtpSecurity.SslOnConnect => SecureSocketOptions.SslOnConnect,
            SmtpSecurity.None => SecureSocketOptions.None,
            _ => SecureSocketOptions.StartTls,
        };

        await client.ConnectAsync(settings.Host, settings.Port, security, cancellationToken).ConfigureAwait(false);
        if (!string.IsNullOrEmpty(settings.UserName))
        {
            await client.AuthenticateAsync(settings.UserName, settings.Password ?? string.Empty, cancellationToken).ConfigureAwait(false);
        }

        await client.SendAsync(new SendRequest(mime), cancellationToken).ConfigureAwait(false);
        await client.DisconnectAsync(quit: true, cancellationToken).ConfigureAwait(false);
    }

    private static ParserOptions CreateStrictAddresses()
    {
        var strict = ParserOptions.Default.Clone();
        strict.AllowAddressesWithoutDomain = false;
        return strict;
    }
}
