// SPDX-License-Identifier: AGPL-3.0-only
// Copyright (C) MK-ITSolutions and contributors

using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging.Abstractions;
using MKITS.SupportSuite.Server.Features.Audit;
using MKITS.SupportSuite.Server.Tests.TestSupport;

namespace MKITS.SupportSuite.Server.Tests.Features;

public sealed class RetentionGuardTests : IDisposable
{
    private readonly TestDatabase _database = new();
    private readonly ManualTimeProvider _time = new();
    private readonly RecordingNotificationOutbox _outbox = new();
    private readonly AuditLog _auditLog;
    private readonly List<RetentionGuard> _guards = [];

    public RetentionGuardTests() => _auditLog = new AuditLog(_database, _time);

    public void Dispose()
    {
        _guards.ForEach(g => g.Dispose());
        _auditLog.Dispose();
        _database.Dispose();
    }

    [Fact]
    public async Task OrdinaryStart_AndMonthsWithoutAnyEntry_MayDelete()
    {
        await WriteAsync();
        _time.Advance(TimeSpan.FromDays(3)); // switched off over the weekend
        var guard = Start();
        Assert.True(await MayDeleteAsync(guard));

        _time.Advance(TimeSpan.FromDays(60)); // the server runs, nobody uses it
        Assert.True(await MayDeleteAsync(guard));
        Assert.Empty(_outbox.Items);
    }

    [Fact]
    public async Task NewServer_MayDelete() => Assert.True(await MayDeleteAsync(Start()));

    [Fact]
    public async Task StartWithADateInTheFuture_WaitsForADay_AlsoAfterARestart()
    {
        await WriteAsync();
        _time.SetClock(TimeSpan.FromDays(3650));
        await WriteAsync(); // by this start, already with the wrong date

        Assert.False(await MayDeleteAsync(Start()));
        var mail = Assert.Single(_outbox.Items);
        Assert.Equal("Mail_ClockJumped_Subject", mail.SubjectKey);
        Assert.Equal("2026-10-01 12:00 UTC", mail.Arguments[0]);

        _time.Advance(TimeSpan.FromHours(20));
        Assert.False(await MayDeleteAsync(Start()));
        Assert.Single(_outbox.Items); // told once

        _time.Advance(TimeSpan.FromHours(5)); // nobody corrected the date: then it is right
        Assert.True(await MayDeleteAsync(Start()));
    }

    [Fact]
    public async Task DateCorrectedInTime_MayDelete_AndNothingWasLost()
    {
        await WriteAsync();
        _time.SetClock(TimeSpan.FromDays(3650));
        var guard = Start();
        Assert.False(await MayDeleteAsync(guard));

        _time.SetClock(TimeSpan.FromDays(-3650));
        _time.Advance(TimeSpan.FromHours(1));

        Assert.True(await MayDeleteAsync(guard));
        Assert.True(await MayDeleteAsync(Start()));
    }

    [Fact]
    public async Task ClockJumpsWhileRunning_Waits()
    {
        await WriteAsync();
        var guard = Start();
        Assert.True(await MayDeleteAsync(guard));

        _time.Advance(TimeSpan.FromHours(1));
        _time.SetClock(TimeSpan.FromDays(40));
        Assert.False(await MayDeleteAsync(guard));

        _time.Advance(RetentionGuard.Hold);
        Assert.True(await MayDeleteAsync(guard));
    }

    [Fact]
    public async Task HistoryRetention_DateInTheFuture_DeletesNothing()
    {
        await WriteAsync();
        _time.SetClock(TimeSpan.FromDays(3650));
        var retention = new HistoryRetention(
            _database, _auditLog, new StaticOptionsMonitor<HistoryOptions>(new HistoryOptions()), _time, NullLogger<HistoryRetention>.Instance, _outbox, Start());

        Assert.Equal((0, 0, 0), await retention.DeleteExpiredAsync(CancellationToken.None));

        await using var db = _database.CreateDbContext();
        Assert.Equal([AuditEventTypes.LoginFailed, AuditEventTypes.ClockJumped], await db.AuditEvents.OrderBy(e => e.Id).Select(e => e.EventType).ToListAsync());
    }

    private RetentionGuard Start()
    {
        var guard = new RetentionGuard(_database, _auditLog, _time, NullLogger<RetentionGuard>.Instance, _outbox);
        _guards.Add(guard);
        return guard;
    }

    private static Task<bool> MayDeleteAsync(RetentionGuard guard) => guard.MayDeleteAsync(CancellationToken.None);

    private Task WriteAsync() => _auditLog.WriteAsync(new AuditEntry(AuditEventTypes.LoginFailed, AuditActorType.Guest, Ip: "203.0.113.7"));
}
