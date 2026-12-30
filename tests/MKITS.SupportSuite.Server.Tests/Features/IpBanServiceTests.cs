// SPDX-License-Identifier: AGPL-3.0-only
// Copyright (C) MK-ITSolutions and contributors

using System.Collections.Concurrent;
using System.Net;
using Microsoft.AspNetCore.Builder;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using MKITS.SupportSuite.Server.Features.Audit;
using MKITS.SupportSuite.Server.Features.IpBans;
using MKITS.SupportSuite.Server.Infrastructure.Data;
using MKITS.SupportSuite.Server.Tests.TestSupport;

namespace MKITS.SupportSuite.Server.Tests.Features;

public sealed class IpBanServiceTests : IDisposable
{
    private static readonly IPAddress Attacker = IPAddress.Parse("203.0.113.7");

    private readonly TestDatabase _database = new();
    private readonly ManualTimeProvider _time = new();
    private readonly IpBanOptions _options = new();
    private readonly AuditLog _auditLog;
    private readonly RecordingNotificationOutbox _notifications = new();
    private readonly IpBanService _service;

    public IpBanServiceTests()
    {
        _auditLog = new AuditLog(_database, _time);
        _service = new IpBanService(
            _database, new StaticOptionsMonitor<IpBanOptions>(_options), new FailureTracker(), _auditLog, _time,
            NullLogger<IpBanService>.Instance, _notifications);
    }

    public void Dispose()
    {
        _auditLog.Dispose();
        _database.Dispose();
    }

    [Fact]
    public async Task Maintenance_WhenTheDatabaseFails_LogsAndKeepsTheServerRunning()
    {
        // An exception escaping a background service stops the whole host (.NET's default) – every session would end.
        var broken = new IpBanService(
            new FailingDatabase(), new StaticOptionsMonitor<IpBanOptions>(_options), new FailureTracker(), _auditLog, _time,
            NullLogger<IpBanService>.Instance);
        var log = new ErrorLog();
        var maintenance = new IpBanMaintenance(
            broken, new FailureTracker(), new StaticOptionsMonitor<IpBanOptions>(_options), _time, log);

        await maintenance.RunOnceAsync(CancellationToken.None); // does not throw

        var (message, exception) = Assert.Single(log.Errors);
        Assert.Contains("IP ban maintenance failed", message, StringComparison.Ordinal);
        Assert.IsType<InvalidOperationException>(exception);

        using var stopping = new CancellationTokenSource();
        await stopping.CancelAsync();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => new IpBanMaintenance(
            _service, new FailureTracker(), new StaticOptionsMonitor<IpBanOptions>(_options), _time, NullLogger<IpBanMaintenance>.Instance)
            .RunOnceAsync(stopping.Token)); // stopping still stops
    }

    [Fact]
    public async Task RecordFailure_FromATrustedProxyAddress_IsNeverCounted()
    {
        var forwarded = new ForwardedHeadersOptions(); // trusts loopback by default
        forwarded.KnownIPNetworks.Add(System.Net.IPNetwork.Parse("172.30.80.0/24"));
        var service = new IpBanService(
            _database, new StaticOptionsMonitor<IpBanOptions>(_options), new FailureTracker(), _auditLog, _time,
            NullLogger<IpBanService>.Instance, _notifications, forwardedHeaders: Options.Create(forwarded));

        // Misconfigured proxy: every client seems to come from the proxy – banning it would lock out everybody.
        for (var i = 0; i < _options.MaxFailures * 2; i++)
        {
            Assert.False(await service.RecordFailureAsync(IPAddress.Parse("172.30.80.1"), FailureKinds.Login));
            Assert.False(await service.RecordFailureAsync(IPAddress.Loopback, FailureKinds.Login));
        }

        Assert.True(service.IsAllowed(IPAddress.Parse("172.30.80.1")));
        Assert.Empty(await service.GetActiveBansAsync());

        // Real clients behind it are counted as before.
        for (var i = 0; i < _options.MaxFailures; i++)
        {
            await service.RecordFailureAsync(IPAddress.Parse("203.0.113.9"), FailureKinds.Login);
        }

        Assert.False(service.IsAllowed(IPAddress.Parse("203.0.113.9")));

        // An automatic ban that covers the proxy anyway (older data, a client's IPv6 /64) is not applied to it;
        // a ban an Admin set is.
        await service.CreateBanAsync("172.30.80.0/24", "auto:login", TimeSpan.FromDays(7), createdByUserId: null);
        Assert.True(service.IsAllowed(IPAddress.Parse("172.30.80.1")));
        await service.CreateBanAsync("172.30.80.1", "admin", TimeSpan.FromHours(1), createdByUserId: Guid.NewGuid());
        Assert.False(service.IsAllowed(IPAddress.Parse("172.30.80.1")));
    }

    [Fact]
    public async Task RecordFailure_BelowThreshold_DoesNotBan()
    {
        for (var i = 0; i < _options.MaxFailures - 1; i++)
        {
            Assert.False(await _service.RecordFailureAsync(Attacker, FailureKinds.Login));
        }

        Assert.True(_service.IsAllowed(Attacker));
    }

    [Fact]
    public async Task RecordFailure_AtThreshold_BansForConfiguredDuration_AndAudits()
    {
        await FailManyTimesAsync(Attacker);

        Assert.False(_service.IsAllowed(Attacker));
        Assert.True(_service.IsAllowed(IPAddress.Parse("203.0.113.8")));

        var bans = await _service.GetActiveBansAsync();
        var ban = Assert.Single(bans);
        Assert.Equal("203.0.113.7/32", ban.Network);
        Assert.Equal("auto:login", ban.Reason);
        Assert.Equal(_time.GetUtcNow() + _options.BanDuration, ban.ExpiresAt);

        await using var db = _database.CreateDbContext();
        Assert.True(await db.AuditEvents.AnyAsync(e => e.EventType == AuditEventTypes.IpBanCreated && e.TargetId == "203.0.113.7/32"));
    }

    [Fact]
    public async Task FindActiveBans_ByAddress_FindsTheNetworkThatContainsIt_AndLimitsTheList()
    {
        for (var i = 0; i < 30; i++)
        {
            await _service.CreateBanAsync($"198.51.100.{i}", "auto:login", TimeSpan.FromDays(7), createdByUserId: null);
            _time.Advance(TimeSpan.FromSeconds(1));
        }

        await _service.CreateBanAsync("2001:db8:1:2::/64", "auto:session_code", TimeSpan.FromDays(7), createdByUserId: null);
        _time.Advance(TimeSpan.FromSeconds(1));
        await _service.CreateBanAsync("192.0.2.0/24", "office printer", TimeSpan.FromDays(7), createdByUserId: null);

        var (newest, total) = await _service.FindActiveBansAsync(null, 10);
        Assert.Equal(32, total);
        Assert.Equal(10, newest.Count);
        Assert.Equal("192.0.2.0/24", newest[0].Network); // newest first

        // The customer reads out the address the blocked page showed: an IPv6 client is banned by its /64.
        var (byIpv6, ipv6Total) = await _service.FindActiveBansAsync(" 2001:db8:1:2:aaaa:bbbb:cccc:dddd ", 10);
        Assert.Equal(1, ipv6Total);
        Assert.Equal("2001:db8:1:2::/64", Assert.Single(byIpv6).Network);
        Assert.Equal("192.0.2.0/24", Assert.Single((await _service.FindActiveBansAsync("192.0.2.77", 10)).Bans).Network);
        Assert.Equal("198.51.100.7/32", Assert.Single((await _service.FindActiveBansAsync("::ffff:198.51.100.7", 10)).Bans).Network);

        // The beginning of an address is text, not the address 198.51.0.100.
        Assert.Equal(30, (await _service.FindActiveBansAsync("198.51.100", 10)).Total);

        // Other text: network, reason, or the reason's text on the page.
        Assert.Equal(1, (await _service.FindActiveBansAsync("wrong session code", 10, ["auto:session_code"])).Total);
        Assert.Equal("192.0.2.0/24", Assert.Single((await _service.FindActiveBansAsync("PRINTER", 10)).Bans).Network);
        Assert.Equal(30, (await _service.FindActiveBansAsync("198.51.100.", 10)).Total);
        Assert.Equal(0, (await _service.FindActiveBansAsync("%", 10)).Total); // taken literally, not as a wildcard
        Assert.Equal(0, (await _service.FindActiveBansAsync("203.0.113.1", 10)).Total);
    }

    [Fact]
    public async Task Ban_Expires_AfterBanDuration()
    {
        await FailManyTimesAsync(Attacker);

        _time.Advance(_options.BanDuration + TimeSpan.FromSeconds(1));

        Assert.True(_service.IsAllowed(Attacker));
    }

    [Fact]
    public async Task FailuresOutsideWindow_DoNotAccumulate()
    {
        for (var i = 0; i < _options.MaxFailures * 2; i++)
        {
            await _service.RecordFailureAsync(Attacker, FailureKinds.Login);
            _time.Advance(_options.Window / (_options.MaxFailures - 1) + TimeSpan.FromSeconds(1));
        }

        Assert.True(_service.IsAllowed(Attacker));
    }

    [Fact]
    public async Task IPv6_IsBannedPerPrefix()
    {
        await FailManyTimesAsync(IPAddress.Parse("2001:db8:1:2::1"));

        Assert.False(_service.IsAllowed(IPAddress.Parse("2001:db8:1:2:ffff::99")));
        Assert.True(_service.IsAllowed(IPAddress.Parse("2001:db8:1:3::1")));
    }

    [Fact]
    public async Task AllowListedNetwork_IsNeverBanned()
    {
        _options.AllowList.Add("203.0.113.0/24");

        await FailManyTimesAsync(Attacker);

        Assert.True(_service.IsAllowed(Attacker));
        Assert.Empty(await _service.GetActiveBansAsync());
    }

    [Fact]
    public void DenyListedNetwork_IsAlwaysRejected()
    {
        _options.DenyList.Add("198.51.100.0/24");

        Assert.False(_service.IsAllowed(IPAddress.Parse("198.51.100.20")));
        Assert.True(_service.IsAllowed(IPAddress.Parse("198.51.101.20")));
    }

    [Fact]
    public async Task DatabaseListEntries_ApplyAfterReload()
    {
        await using (var db = _database.CreateDbContext())
        {
            db.IpListEntries.Add(new IpListEntry { Id = Guid.NewGuid(), Network = "192.0.2.0/24", ListType = IpListType.Deny, CreatedAt = _time.GetUtcNow() });
            await db.SaveChangesAsync();
        }

        await _service.ReloadAsync();

        Assert.False(_service.IsAllowed(IPAddress.Parse("192.0.2.1")));
    }

    [Fact]
    public async Task LiftBan_AllowsAgain_AndCannotBeRepeated()
    {
        await FailManyTimesAsync(Attacker);
        var ban = Assert.Single(await _service.GetActiveBansAsync());
        var admin = Guid.NewGuid();

        Assert.True(await _service.LiftBanAsync(ban.Id, admin));
        Assert.True(_service.IsAllowed(Attacker));
        Assert.False(await _service.LiftBanAsync(ban.Id, admin));
    }

    [Fact]
    public async Task LiftBan_LiftsEveryActiveBanOfTheNetwork()
    {
        var automatic = await _service.CreateBanAsync("203.0.113.7", "auto:login", TimeSpan.FromDays(7), createdByUserId: null);
        await _service.CreateBanAsync("203.0.113.7/32", "manual", null, Guid.NewGuid());
        await _service.CreateBanAsync("203.0.113.0/24", "manual", null, Guid.NewGuid());

        Assert.True(await _service.LiftBanAsync(automatic.Id, Guid.NewGuid()));

        Assert.Equal("203.0.113.0/24", Assert.Single(await _service.GetActiveBansAsync()).Network); // another network: stays
    }

    [Fact]
    public async Task LocksOut_ChangesThatWouldBlockTheOwnAddress()
    {
        var office = System.Net.IPNetwork.Parse("203.0.113.0/24");
        var elsewhere = System.Net.IPNetwork.Parse("198.51.100.0/24");

        Assert.True(_service.LocksOut(Attacker, office, IpListChange.Ban));
        Assert.True(_service.LocksOut(Attacker, office, IpListChange.Deny));
        Assert.False(_service.LocksOut(Attacker, elsewhere, IpListChange.Ban));
        Assert.False(_service.LocksOut(null, office, IpListChange.Ban)); // unknown address: nothing to compare

        // On the allow list a ban has no effect – but then removing the entry would lock out.
        Assert.Null(await _service.AddListEntryAsync("203.0.113.7", IpListType.Allow, null, Guid.NewGuid()));
        Assert.False(_service.LocksOut(Attacker, office, IpListChange.Ban));
        Assert.False(_service.LocksOut(Attacker, System.Net.IPNetwork.Parse("203.0.113.7/32"), IpListChange.RemoveAllow));
        Assert.Null(await _service.AddListEntryAsync("203.0.113.0/24", IpListType.Deny, null, Guid.NewGuid()));
        Assert.True(_service.LocksOut(Attacker, System.Net.IPNetwork.Parse("203.0.113.7/32"), IpListChange.RemoveAllow));
        Assert.True(_service.IsAllowed(Attacker)); // asking changes nothing
    }

    [Fact]
    public async Task ResetFailures_AfterSuccess_StartsCountingAgain()
    {
        for (var i = 0; i < _options.MaxFailures - 1; i++)
        {
            await _service.RecordFailureAsync(Attacker, FailureKinds.Login);
        }

        _service.ResetFailures(Attacker);

        Assert.False(await _service.RecordFailureAsync(Attacker, FailureKinds.Login));
        Assert.True(_service.IsAllowed(Attacker));
    }

    [Fact]
    public async Task AutomaticBan_NotifiesAdmins_ManualBanDoesNot()
    {
        await _service.CreateBanAsync("192.0.2.9", "manual", TimeSpan.FromDays(1), createdByUserId: Guid.NewGuid());
        Assert.Empty(_notifications.Items);

        await FailManyTimesAsync(Attacker);

        var notification = Assert.Single(_notifications.Items);
        Assert.Equal("Mail_IpBanned_Subject", notification.SubjectKey);
        Assert.Equal("203.0.113.7/32", notification.Arguments[0]);
    }

    [Fact]
    public async Task ListEntries_AddAndRemove_TakeEffectImmediately()
    {
        var admin = Guid.NewGuid();

        Assert.Null(await _service.AddListEntryAsync("192.0.2.0/24", IpListType.Deny, "test", admin));
        Assert.False(_service.IsAllowed(IPAddress.Parse("192.0.2.10")));

        var entry = Assert.Single(await _service.GetListEntriesAsync());
        Assert.True(await _service.RemoveListEntryAsync(entry.Id, admin));
        Assert.True(_service.IsAllowed(IPAddress.Parse("192.0.2.10")));
        Assert.False(await _service.RemoveListEntryAsync(entry.Id, admin));
    }

    [Fact]
    public async Task ListEntries_InvalidOrDuplicate_AreRejected()
    {
        var admin = Guid.NewGuid();

        Assert.Equal("IpBans_Error_InvalidNetwork", await _service.AddListEntryAsync("not-a-network", IpListType.Allow, null, admin));
        Assert.Null(await _service.AddListEntryAsync("198.51.100.4", IpListType.Allow, null, admin));
        Assert.Equal("IpBans_Error_Duplicate", await _service.AddListEntryAsync("198.51.100.4/32", IpListType.Allow, null, admin));
    }

    [Fact]
    public async Task AllowListEntryFromDatabase_PreventsBans()
    {
        await _service.AddListEntryAsync("203.0.113.0/24", IpListType.Allow, "office", Guid.NewGuid());

        await FailManyTimesAsync(Attacker);

        Assert.True(_service.IsAllowed(Attacker));
    }

    [Fact]
    public void UnknownAddress_IsAllowed()
    {
        Assert.True(_service.IsAllowed(null));
    }

    private async Task FailManyTimesAsync(IPAddress address)
    {
        for (var i = 0; i < _options.MaxFailures; i++)
        {
            await _service.RecordFailureAsync(address, FailureKinds.Login);
        }
    }

    /// <summary>Keeps the Error-level entries.</summary>
    private sealed class ErrorLog : ILogger<IpBanMaintenance>
    {
        public ConcurrentQueue<(string Message, Exception? Exception)> Errors { get; } = new();

        public IDisposable? BeginScope<TState>(TState state)
            where TState : notnull => null;

        public bool IsEnabled(LogLevel logLevel) => true;

        public void Log<TState>(LogLevel logLevel, EventId eventId, TState state, Exception? exception, Func<TState, Exception?, string> formatter)
        {
            if (logLevel == LogLevel.Error)
            {
                Errors.Enqueue((formatter(state, exception), exception));
            }
        }
    }

    /// <summary>The database cannot be reached (locked for longer than its timeout, say).</summary>
    private sealed class FailingDatabase : IDbContextFactory<MkitsDbContext>
    {
        public MkitsDbContext CreateDbContext() => throw new InvalidOperationException("database is locked");
    }
}
