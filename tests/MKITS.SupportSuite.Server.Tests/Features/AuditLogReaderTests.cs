// SPDX-License-Identifier: AGPL-3.0-only
// Copyright (C) MK-ITSolutions and contributors

using System.Globalization;
using System.Reflection;
using MKITS.SupportSuite.Server.Features.Audit;
using MKITS.SupportSuite.Server.Features.Devices;
using MKITS.SupportSuite.Server.Features.Identity;
using MKITS.SupportSuite.Server.Tests.TestSupport;

namespace MKITS.SupportSuite.Server.Tests.Features;

public sealed class AuditLogReaderTests : IDisposable
{
    private readonly TestDatabase _database = new();
    private readonly AuditLog _auditLog;
    private readonly AuditLogReader _reader;

    public AuditLogReaderTests()
    {
        _auditLog = new AuditLog(_database, new ManualTimeProvider());
        _reader = new AuditLogReader(_database);
    }

    public void Dispose()
    {
        _auditLog.Dispose();
        _database.Dispose();
    }

    [Fact]
    public async Task Query_FiltersByEventTypePrefix_NewestFirst()
    {
        await SeedAsync();

        var page = await _reader.QueryAsync(new AuditQuery(EventTypePrefix: "ipban."));

        Assert.Equal(2, page.TotalCount);
        Assert.All(page.Items, e => Assert.StartsWith("ipban.", e.EventType, StringComparison.Ordinal));
        Assert.True(page.Items[0].Id > page.Items[1].Id);
    }

    [Fact]
    public async Task Query_TextSearch_MatchesIpTargetAndDetails()
    {
        await SeedAsync();

        Assert.Equal(1, (await _reader.QueryAsync(new AuditQuery(Text: "198.51.100.1"))).TotalCount);
        Assert.Equal(1, (await _reader.QueryAsync(new AuditQuery(Text: "203.0.113.0/24"))).TotalCount);
        Assert.Equal(1, (await _reader.QueryAsync(new AuditQuery(Text: "wrong_password"))).TotalCount);
    }

    [Fact]
    public async Task Query_TextSearch_FindsEntriesByTheNamesThePageShows()
    {
        var user = new MkitsUser { Id = Guid.CreateVersion7(), UserName = "sam", NormalizedUserName = "SAM", Email = "sam@example.test", DisplayName = "Sam" };
        var group = new DeviceGroup { Id = Guid.CreateVersion7(), Name = "Bakery" };
        await using (var db = _database.CreateDbContext())
        {
            db.Users.Add(user);
            db.DeviceGroups.Add(group);
            await db.SaveChangesAsync();
        }

        await SeedAsync();
        await _auditLog.WriteAsync(new AuditEntry(AuditEventTypes.RecordingViewed, AuditActorType.User, ActorId: user.Id.ToString()));
        await _auditLog.WriteAsync(new AuditEntry(AuditEventTypes.GroupChanged, AuditActorType.User, TargetType: "group", TargetId: group.Id.ToString()));

        var byUser = await _reader.QueryAsync(new AuditQuery(Text: "SAM"));
        var byGroup = await _reader.QueryAsync(new AuditQuery(Text: "baker"));
        var names = await _reader.NamesAsync();

        Assert.Equal(AuditEventTypes.RecordingViewed, Assert.Single(byUser.Items).EventType);
        Assert.Equal(AuditEventTypes.GroupChanged, Assert.Single(byGroup.Items).EventType);
        Assert.Equal("sam", names[user.Id.ToString()]);
        Assert.Equal("Bakery", names[group.Id.ToString()]);
    }

    [Fact]
    public async Task DeletedUser_KeepsTheName_FromTheEntryOfTheDeletion()
    {
        var id = Guid.CreateVersion7().ToString();
        await SeedAsync();
        await _auditLog.WriteAsync(new AuditEntry(AuditEventTypes.RecordingViewed, AuditActorType.User, ActorId: id));
        await _auditLog.WriteAsync(new AuditEntry(
            AuditEventTypes.UserDeleted, AuditActorType.User, TargetType: "user", TargetId: id,
            Details: new Dictionary<string, string?> { [UserAdministration.UserNameDetail] = "jörg" }));

        var names = await _reader.NamesAsync(name => name + " (gone)");
        var found = await _reader.QueryAsync(new AuditQuery(Text: "JÖRG"));

        Assert.Equal("jörg (gone)", names[id]);
        Assert.Equal(2, found.TotalCount);
        Assert.Equal(AuditEventTypes.UserDeleted, found.Items[0].EventType);
        Assert.Equal(AuditEventTypes.RecordingViewed, found.Items[1].EventType);
    }

    [Fact]
    public void Areas_CoverEveryEventType()
    {
        var used = typeof(AuditEventTypes).GetFields(BindingFlags.Public | BindingFlags.Static)
            .Where(f => f.IsLiteral)
            .Select(f => ((string)f.GetRawConstantValue()!).Split('.')[0])
            .Distinct(StringComparer.Ordinal);

        Assert.Equal(used.Order(StringComparer.Ordinal), AuditEventTypes.Areas.Order(StringComparer.Ordinal));
    }

    [Fact]
    public async Task Query_WildcardsInSearchText_AreLiteral()
    {
        await SeedAsync();

        // Unescaped, "%done" would match "100% done"; as a literal it occurs nowhere.
        Assert.Equal(0, (await _reader.QueryAsync(new AuditQuery(Text: "%done"))).TotalCount);
        Assert.Equal(1, (await _reader.QueryAsync(new AuditQuery(Text: "100%"))).TotalCount);
    }

    [Fact]
    public async Task Query_Pages()
    {
        await SeedAsync();

        var page = await _reader.QueryAsync(new AuditQuery(Page: 2, PageSize: 2));

        Assert.Equal(5, page.TotalCount);
        Assert.Equal(3, page.PageCount);
        Assert.Equal(2, page.Items.Count);
    }

    [Fact]
    public async Task Export_AppliesFilters_OldestFirst_AndHasCsvLines()
    {
        await SeedAsync();

        var all = new List<AuditEvent>();
        await foreach (var entry in _reader.ExportAsync(new AuditQuery()))
        {
            all.Add(entry);
        }

        var bans = new List<AuditEvent>();
        await foreach (var entry in _reader.ExportAsync(new AuditQuery(EventTypePrefix: "ipban.")))
        {
            bans.Add(entry);
        }

        Assert.Equal(5, all.Count); // no paging
        Assert.Equal(all.Select(e => e.Id).Order(), all.Select(e => e.Id));
        Assert.Equal([AuditEventTypes.IpBanCreated, AuditEventTypes.IpBanLifted], bans.Select(e => e.EventType));

        using var writer = new StringWriter(CultureInfo.InvariantCulture);
        await AuditCsv.WriteAsync(writer, _reader.ExportAsync(new AuditQuery(Text: "wrong_password")), _ => null);
        var lines = writer.ToString().Split("\r\n");
        Assert.Equal(AuditCsv.Header, lines[0]);
        Assert.Contains(",auth.login_failed,Guest,,,198.51.100.1,,,\"{\"\"reason\"\":\"\"wrong_password\"\"}\",", lines[1], StringComparison.Ordinal);
        Assert.Equal(3, lines.Length); // header, one entry, empty rest after the last CRLF
        Assert.Equal(string.Empty, lines[2]);
    }

    private async Task SeedAsync()
    {
        await _auditLog.WriteAsync(new AuditEntry(AuditEventTypes.ServerStarted, AuditActorType.System));
        await _auditLog.WriteAsync(new AuditEntry(AuditEventTypes.LoginFailed, AuditActorType.Guest, Ip: "198.51.100.1",
            Details: new Dictionary<string, string?> { ["reason"] = "wrong_password" }));
        await _auditLog.WriteAsync(new AuditEntry(AuditEventTypes.IpBanCreated, AuditActorType.System, TargetType: "network", TargetId: "203.0.113.0/24"));
        await _auditLog.WriteAsync(new AuditEntry(AuditEventTypes.IpBanLifted, AuditActorType.User, TargetType: "network", TargetId: "192.0.2.1/32"));
        await _auditLog.WriteAsync(new AuditEntry(AuditEventTypes.UserChanged, AuditActorType.User,
            Details: new Dictionary<string, string?> { ["note"] = "100% done" }));
    }
}
