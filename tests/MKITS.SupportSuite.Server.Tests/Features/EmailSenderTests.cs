// SPDX-License-Identifier: AGPL-3.0-only
// Copyright (C) MK-ITSolutions and contributors

using MKITS.SupportSuite.Server.Features.Notifications;
using MKITS.SupportSuite.Server.Tests.TestSupport;

namespace MKITS.SupportSuite.Server.Tests.Features;

/// <summary>Address errors give a reason the Admin can act on, before any connection is made.</summary>
public sealed class EmailSenderTests
{
    [Theory]
    [InlineData("mkits", "admin@example.test", "Mkits:Smtp:From")]
    [InlineData("MKITS <mkits@example.test>", "no-at-sign", "recipient")]
    public async Task SendAsync_InvalidAddress_SaysWhichOne(string from, string to, string named)
    {
        var sender = new MailKitEmailSender(new StaticOptionsMonitor<SmtpOptions>(new SmtpOptions { Host = "smtp.invalid", From = from }));

        var error = await Assert.ThrowsAsync<InvalidOperationException>(() => sender.SendAsync(new EmailMessage(to, "Test", "Body")));

        Assert.Contains(named, error.Message, StringComparison.Ordinal);
    }
}
