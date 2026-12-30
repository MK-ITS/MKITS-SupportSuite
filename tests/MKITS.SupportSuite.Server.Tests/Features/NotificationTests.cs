// SPDX-License-Identifier: AGPL-3.0-only
// Copyright (C) MK-ITSolutions and contributors

using System.Collections.Concurrent;
using Microsoft.AspNetCore.Identity;
using Microsoft.AspNetCore.TestHost;
using Microsoft.Extensions.DependencyInjection;
using MKITS.SupportSuite.Server.Features.Identity;
using MKITS.SupportSuite.Server.Features.Notifications;
using MKITS.SupportSuite.Server.Tests.TestSupport;

namespace MKITS.SupportSuite.Server.Tests.Features;

public sealed class NotificationTests : IDisposable
{
    private static readonly string[] ReachableAdmins = ["anna@example.test", "cora@example.test"];

    private readonly MkitsWebApplicationFactory _baseFactory = new();

    public void Dispose() => _baseFactory.Dispose();

    [Fact]
    public async Task IpBanned_IsSentToEveryActiveAdmin_InTheirLanguage()
    {
        var (factory, mails) = CreateFactory(maxPerHour: 20);
        using (factory)
        {
            await CreateAdminAsync(factory, "anna", "anna@example.test", "de");
            await CreateAdminAsync(factory, "bob", "bob@example.test", "en");
            await CreateAdminAsync(factory, "carl", "carl@example.test", "en", disabled: true);

            var dispatcher = factory.Services.GetRequiredService<AdminNotificationDispatcher>();
            await dispatcher.DeliverAsync(AdminNotification.IpBanned("203.0.113.7/32", "auto:login", null), CancellationToken.None);

            Assert.Equal(2, mails.Sent.Count);
            Assert.Contains(mails.Sent, m => m.To == "anna@example.test" && m.Subject.Contains("gesperrt", StringComparison.Ordinal) && m.Body.Contains("203.0.113.7/32", StringComparison.Ordinal) && m.Body.Contains("falsches Passwort", StringComparison.Ordinal));
            Assert.Contains(mails.Sent, m => m.To == "bob@example.test" && m.Subject.Contains("banned", StringComparison.Ordinal));
            Assert.DoesNotContain(mails.Sent, m => m.To == "carl@example.test");
        }
    }

    [Fact]
    public async Task Delivery_IsThrottledPerHour()
    {
        var (factory, mails) = CreateFactory(maxPerHour: 1);
        using (factory)
        {
            await CreateAdminAsync(factory, "anna", "anna@example.test", "en");
            var dispatcher = factory.Services.GetRequiredService<AdminNotificationDispatcher>();

            await dispatcher.DeliverAsync(AdminNotification.IpBanned("203.0.113.7/32", "auto:login", null), CancellationToken.None);
            await dispatcher.DeliverAsync(AdminNotification.IpBanned("203.0.113.8/32", "auto:login", null), CancellationToken.None);

            Assert.Single(mails.Sent);
        }
    }

    [Fact]
    public async Task Delivery_AfterManyBans_StillSendsTheRareNotifications()
    {
        // An attack that gets many addresses banned uses up the hourly limit – the e-mail about a tampered audit log, an
        // expiring certificate or a full disk must still arrive.
        var (factory, mails) = CreateFactory(maxPerHour: 2);
        using (factory)
        {
            await CreateAdminAsync(factory, "anna", "anna@example.test", "en");
            var dispatcher = factory.Services.GetRequiredService<AdminNotificationDispatcher>();
            for (var i = 0; i < 5; i++)
            {
                await dispatcher.DeliverAsync(AdminNotification.IpBanned($"203.0.113.{i}/32", "auto:login", null), CancellationToken.None);
            }

            await dispatcher.DeliverAsync(AdminNotification.AuditIntegrityFailed(7), CancellationToken.None);
            await dispatcher.DeliverAsync(AdminNotification.CertificateExpiring("support.example.test", "2027-01-10", "5"), CancellationToken.None);
            await dispatcher.DeliverAsync(AdminNotification.DiskSpaceLow("100", "2048"), CancellationToken.None);

            Assert.Equal(2 + 3, mails.Sent.Count);
            Assert.Equal(2, mails.Sent.Count(m => m.Body.Contains("203.0.113.", StringComparison.Ordinal)));
        }
    }

    [Fact]
    public async Task Delivery_RetriesAShortMailServerOutage_AndOneBadAddressDoesNotStopTheOthers()
    {
        var flaky = new FlakyEmailSender(failFirst: 1, alwaysFailFor: "broken@example.test");
        var (factory, _) = CreateFactory(maxPerHour: 20, sender: flaky);
        using (factory)
        {
            await CreateAdminAsync(factory, "anna", "anna@example.test", "en");
            await CreateAdminAsync(factory, "bert", "broken@example.test", "en");
            await CreateAdminAsync(factory, "cora", "cora@example.test", "en");
            var dispatcher = factory.Services.GetRequiredService<AdminNotificationDispatcher>();
            dispatcher.RetryDelays = [TimeSpan.Zero, TimeSpan.Zero];

            await dispatcher.DeliverAsync(AdminNotification.AuditIntegrityFailed(7), CancellationToken.None);

            // The first attempt failed (the server was down for a moment), the retry got through; the broken address
            // was tried three times and given up – and the Admin after it still got the e-mail.
            Assert.Equal(ReachableAdmins, flaky.Delivered.Order(StringComparer.Ordinal));
            Assert.Equal(3, flaky.AttemptsFor("broken@example.test"));
        }
    }

    [Fact]
    public async Task Outbox_FloodOfBans_DoesNotPushOutARareNotification()
    {
        // The mail server is slow, the queue fills with bans: the queued integrity failure must survive and come first.
        var outbox = new AdminNotificationOutbox();
        outbox.Enqueue(AdminNotification.AuditIntegrityFailed(7));
        for (var i = 0; i < 2000; i++)
        {
            outbox.Enqueue(AdminNotification.IpBanned($"198.51.100.{i % 256}/32", "auto:login", null));
        }

        Assert.True(outbox.TryDequeue(out var first));
        Assert.Equal("Mail_AuditIntegrityFailed_Subject", first.SubjectKey);

        var bans = 0;
        while (outbox.TryDequeue(out _))
        {
            bans++;
        }

        Assert.Equal(500, bans); // bounded: the oldest bans were dropped
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(5));
        var waiting = outbox.WaitAsync(timeout.Token);
        Assert.False(waiting.IsCompleted);
        outbox.Enqueue(AdminNotification.DiskSpaceLow("100", "2048"));
        await waiting; // either queue wakes the dispatcher
        Assert.True(outbox.TryDequeue(out var next));
        Assert.Equal("Mail_DiskSpaceLow_Subject", next.SubjectKey);
    }

    [Theory]
    [InlineData(null, null, true)]
    [InlineData("smtp.example.test", "MKITS <mkits@example.test>", true)]
    [InlineData("smtp.example.test", null, false)]
    [InlineData("smtp.example.test", "not an address", false)]
    public void SmtpOptions_Validation(string? host, string? from, bool valid)
    {
        var result = new SmtpOptionsValidator().Validate(null, new SmtpOptions { Host = host, From = from });

        Assert.Equal(valid, result.Succeeded);
    }

    private (FactoryHandle factory, FakeEmailSender mails) CreateFactory(int maxPerHour, IEmailSender? sender = null)
    {
        var mails = new FakeEmailSender();
        var factory = _baseFactory.WithWebHostBuilder(builder =>
        {
            builder.UseSetting("Mkits:Smtp:Host", "smtp.example.test");
            builder.UseSetting("Mkits:Smtp:From", "MKITS <mkits@example.test>");
            builder.UseSetting("Mkits:Smtp:MaxNotificationsPerHour", maxPerHour.ToString(System.Globalization.CultureInfo.InvariantCulture));
            builder.ConfigureTestServices(services => services.AddSingleton<IEmailSender>(sender ?? mails));
        });

        return (new FactoryHandle(factory), mails);
    }

    private static async Task CreateAdminAsync(FactoryHandle factory, string name, string email, string culture, bool disabled = false)
    {
        await using var scope = factory.Services.CreateAsyncScope();
        var users = scope.ServiceProvider.GetRequiredService<UserManager<MkitsUser>>();
        var user = new MkitsUser { Id = Guid.NewGuid(), UserName = name, Email = email, DisplayName = name, UiCulture = culture, IsDisabled = disabled };
        Assert.True((await users.CreateAsync(user, "a long test passphrase")).Succeeded);
        Assert.True((await users.AddToRoleAsync(user, Roles.Admin)).Succeeded);
    }

    /// <summary>Fails the first <paramref name="failFirst"/> attempts overall, and every attempt for one address.</summary>
    private sealed class FlakyEmailSender(int failFirst, string alwaysFailFor) : IEmailSender
    {
        private readonly ConcurrentQueue<string> _attempts = new();
        private int _failuresLeft = failFirst;

        public ConcurrentQueue<string> Delivered { get; } = new();

        public int AttemptsFor(string address) => _attempts.Count(a => a == address);

        public Task SendAsync(EmailMessage message, CancellationToken cancellationToken = default)
        {
            _attempts.Enqueue(message.To);
            if (message.To == alwaysFailFor || Interlocked.Decrement(ref _failuresLeft) >= 0)
            {
                throw new IOException("421 Service not available");
            }

            Delivered.Enqueue(message.To);
            return Task.CompletedTask;
        }
    }

    /// <summary>Small wrapper so the derived factory can be used with <c>using</c> and passed around.</summary>
    private sealed class FactoryHandle(Microsoft.AspNetCore.Mvc.Testing.WebApplicationFactory<Program> inner) : IDisposable
    {
        public IServiceProvider Services => inner.Services;

        public void Dispose() => inner.Dispose();
    }
}
