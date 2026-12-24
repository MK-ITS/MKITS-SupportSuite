// SPDX-License-Identifier: AGPL-3.0-only
// Copyright (C) MK-ITSolutions and contributors

using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging.Abstractions;
using MKITS.SupportSuite.Server.Features.Audit;
using MKITS.SupportSuite.Server.Features.Identity;
using MKITS.SupportSuite.Server.Features.IpBans;
using MKITS.SupportSuite.Server.Features.Recordings;
using MKITS.SupportSuite.Server.Features.Sessions;
using MKITS.SupportSuite.Server.Tests.TestSupport;

namespace MKITS.SupportSuite.Server.Tests.Features;

public sealed class HistoryRetentionTests : IDisposable
{
    private readonly TestDatabase _database = new();
    private readonly ManualTimeProvider _time = new();
    private readonly AuditLog _auditLog;
    private readonly Guid _owner;

    public HistoryRetentionTests()
    {
        _auditLog = new AuditLog(_database, _time);
        var user = new MkitsUser
        {
            Id = Guid.NewGuid(),
            UserName = "owner",
            NormalizedUserName = "OWNER",
            DisplayName = "Owner",
            SecurityStamp = Guid.NewGuid().ToString(),
        };
        using var db = _database.CreateDbContext();
        db.Users.Add(user);
        db.SaveChanges();
        _owner = user.Id;
    }

    public void Dispose()
    {
        _auditLog.Dispose();
        _database.Dispose();
    }

    [Fact]
    public async Task DeleteExpired_RemovesOldHistory_KeepsRecentAndStillNeeded()
    {
        var old = _time.GetUtcNow();
        var oldSession = await AddSessionAsync(SessionStatus.Ended, endedAt: old);
        var recorded = await AddSessionAsync(SessionStatus.Ended, endedAt: old, withRecording: true);
        var running = await AddSessionAsync(SessionStatus.Active, endedAt: null);
        await AddBanAsync(expiresAt: old, liftedAt: null);         // expired long ago
        var permanent = await AddBanAsync(expiresAt: null, liftedAt: null);
        await _auditLog.WriteAsync(new AuditEntry(AuditEventTypes.LoginFailed, AuditActorType.Guest, Ip: "203.0.113.7"));

        _time.Advance(TimeSpan.FromDays(91));
        var recent = await AddSessionAsync(SessionStatus.Ended, endedAt: _time.GetUtcNow());
        var retention = Create(new HistoryOptions());

        var (auditEntries, sessions, ipBans) = await retention.DeleteExpiredAsync(CancellationToken.None);

        Assert.Equal((1, 1, 1), (auditEntries, sessions, ipBans));
        await using var db = _database.CreateDbContext();
        var left = await db.Sessions.Select(s => s.Id).ToListAsync();
        Assert.DoesNotContain(oldSession, left);
        Assert.Contains(recorded, left); // its recording still names it
        Assert.Contains(running, left);
        Assert.Contains(recent, left);
        Assert.Equal(permanent, Assert.Single(await db.IpBans.Select(b => b.Id).ToListAsync()));
        Assert.True((await _auditLog.VerifyAsync()).IsValid);
    }

    [Fact]
    public async Task DeleteExpired_ZeroDays_KeepsEverything()
    {
        await AddSessionAsync(SessionStatus.Ended, endedAt: _time.GetUtcNow());
        _time.Advance(TimeSpan.FromDays(3650));

        Assert.Equal((0, 0, 0), await Create(new HistoryOptions { RetentionDays = 0 }).DeleteExpiredAsync(CancellationToken.None));
    }

    [Fact]
    public async Task DamagedChain_IsReportedOnce_AndOldEntriesAreKeptForTheEvidenceHold()
    {
        await _auditLog.WriteAsync(new AuditEntry(AuditEventTypes.LoginFailed, AuditActorType.Guest, Ip: "203.0.113.7"));
        await _auditLog.WriteAsync(new AuditEntry(AuditEventTypes.LoginFailed, AuditActorType.Guest, Ip: "203.0.113.8"));
        await using (var db = _database.CreateDbContext())
        {
            await db.Database.ExecuteSqlRawAsync("UPDATE AuditEvents SET Ip = '198.51.100.99' WHERE Id = 1"); // covering tracks
        }

        _time.Advance(TimeSpan.FromDays(91)); // both entries are past the retention period
        var outbox = new RecordingNotificationOutbox();
        var retention = Create(new HistoryOptions(), outbox);

        // Found: reported, and deleting the old entries would erase the evidence.
        Assert.Equal(0, (await retention.DeleteExpiredAsync(CancellationToken.None)).AuditEntries);
        var notice = Assert.Single(outbox.Items);
        Assert.Equal("Mail_AuditIntegrityFailed_Subject", notice.SubjectKey);
        Assert.Equal("1", Assert.Single(notice.Arguments));

        // Checked again the next day: still kept, not reported twice.
        _time.Advance(HistoryRetention.AuditInterval);
        Assert.Equal(0, (await retention.DeleteExpiredAsync(CancellationToken.None)).AuditEntries);
        Assert.Single(outbox.Items);

        // A restart (a new instance) neither repeats the e-mail nor restarts the hold: the report is in the audit log.
        var restarted = Create(new HistoryOptions(), outbox);
        _time.Advance(HistoryRetention.AuditInterval);
        Assert.Equal(0, (await restarted.DeleteExpiredAsync(CancellationToken.None)).AuditEntries);
        Assert.Single(outbox.Items);

        // After the hold – counted from the first report – the configured retention goes on: personal data is not kept forever.
        _time.Advance(HistoryRetention.EvidenceHold - (2 * HistoryRetention.AuditInterval));
        Assert.True((await restarted.DeleteExpiredAsync(CancellationToken.None)).AuditEntries > 0);
    }

    [Fact]
    public async Task DamagedChain_IsReportedAlsoWhenNothingIsEverDeleted()
    {
        await _auditLog.WriteAsync(new AuditEntry(AuditEventTypes.LoginFailed, AuditActorType.Guest, Ip: "203.0.113.7"));
        await using (var db = _database.CreateDbContext())
        {
            await db.Database.ExecuteSqlRawAsync("UPDATE AuditEvents SET Ip = '198.51.100.99' WHERE Id = 1");
        }

        var outbox = new RecordingNotificationOutbox();

        await Create(new HistoryOptions { RetentionDays = 0 }, outbox).DeleteExpiredAsync(CancellationToken.None);

        Assert.Single(outbox.Items);
    }

    [Theory]
    [InlineData(-1, false)]
    [InlineData(0, true)]
    [InlineData(90, true)]
    [InlineData(36501, false)]
    public void Validator_ChecksTheRange(int days, bool valid)
    {
        Assert.Equal(valid, new HistoryOptionsValidator().Validate(null, new HistoryOptions { RetentionDays = days }).Succeeded);
    }

    private HistoryRetention Create(HistoryOptions options, RecordingNotificationOutbox? outbox = null) =>
        new(_database, _auditLog, new StaticOptionsMonitor<HistoryOptions>(options), _time, NullLogger<HistoryRetention>.Instance, outbox);

    private async Task<Guid> AddSessionAsync(SessionStatus status, DateTimeOffset? endedAt, bool withRecording = false)
    {
        await using var db = _database.CreateDbContext();
        var session = new SupportSession
        {
            Id = Guid.NewGuid(),
            Kind = SessionKind.AdHoc,
            Status = status,
            OwnerUserId = _owner,
            CreatedAt = _time.GetUtcNow(),
            EndedAt = endedAt,
        };
        db.Sessions.Add(session);
        if (withRecording)
        {
            db.Recordings.Add(new Recording
            {
                Id = Guid.NewGuid(),
                SessionId = session.Id,
                FileName = "r.bin",
                KeyId = "k",
                CreatedAt = _time.GetUtcNow(),
                ExpiresAt = _time.GetUtcNow().AddDays(365),
            });
        }

        await db.SaveChangesAsync();
        return session.Id;
    }

    private async Task<Guid> AddBanAsync(DateTimeOffset? expiresAt, DateTimeOffset? liftedAt)
    {
        await using var db = _database.CreateDbContext();
        var ban = new IpBan
        {
            Id = Guid.NewGuid(),
            Network = "203.0.113.7/32",
            Reason = "test",
            CreatedAt = _time.GetUtcNow(),
            ExpiresAt = expiresAt,
            LiftedAt = liftedAt,
        };
        db.IpBans.Add(ban);
        await db.SaveChangesAsync();
        return ban.Id;
    }
}
