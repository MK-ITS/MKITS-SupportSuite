// SPDX-License-Identifier: AGPL-3.0-only
// Copyright (C) MK-ITSolutions and contributors

using System.Net;
using System.Security.Cryptography;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging.Abstractions;
using MKITS.SupportSuite.Common.Protocol;
using MKITS.SupportSuite.Server.Features.Audit;
using MKITS.SupportSuite.Server.Features.Devices;
using MKITS.SupportSuite.Server.Features.Identity;
using MKITS.SupportSuite.Server.Features.IpBans;
using MKITS.SupportSuite.Server.Infrastructure.Data;
using MKITS.SupportSuite.Server.Tests.TestSupport;

namespace MKITS.SupportSuite.Server.Tests.Features;

public sealed class DeviceServiceTests : IDisposable
{
    private static readonly IPAddress Agent = IPAddress.Parse("198.51.100.30");
    private static readonly DeviceInfo Info = new("PC-0815", "windows", "Windows 11 Pro", "10.0.26100", "0.1.0");

    private readonly TestDatabase _database = new();
    private readonly ManualTimeProvider _time = new();
    private readonly IpBanOptions _banOptions = new();
    private readonly AuditLog _auditLog;
    private readonly IpBanService _ipBans;
    private readonly DeviceSightings _sightings;
    private readonly DeviceService _service;
    private readonly Guid _admin;
    private readonly Guid _supporter;
    private readonly ECDsa _deviceKey = ECDsa.Create(ECCurve.NamedCurves.nistP256);

    public DeviceServiceTests()
    {
        _auditLog = new AuditLog(_database, _time);
        _ipBans = new IpBanService(
            _database, new StaticOptionsMonitor<IpBanOptions>(_banOptions), new FailureTracker(), _auditLog, _time,
            NullLogger<IpBanService>.Instance);
        _sightings = new DeviceSightings(_database);
        _service = new DeviceService(_database, _ipBans, _auditLog, _time, _sightings);
        _admin = AddUser("admin", "Admin");
        _supporter = AddUser("alice", "Alice Supporter");
    }

    public void Dispose()
    {
        _deviceKey.Dispose();
        _service.Dispose();
        _auditLog.Dispose();
        _database.Dispose();
    }

    [Fact]
    public async Task ListGroups_AreOrderedAsPeopleExpect()
    {
        foreach (var name in new[] { "Zebra", "Customer 10", "apple", "customer 2" })
        {
            Assert.NotNull((await _service.CreateGroupAsync(_admin, name, null, DeviceConsentPolicy.Ask, false)).Id);
        }

        Assert.Equal("apple|customer 2|Customer 10|Zebra", string.Join('|', (await _service.ListGroupsAsync()).Select(g => g.Name)));
    }

    [Fact]
    public async Task CreateGroup_RejectsEmptyAndDuplicateNames()
    {
        Assert.Equal(DeviceService.ErrorNameRequired, (await _service.CreateGroupAsync(_admin, "  ", null, DeviceConsentPolicy.Ask, false)).ErrorKey);
        Assert.NotNull((await _service.CreateGroupAsync(_admin, " Customer A ", null, DeviceConsentPolicy.Notify, false)).Id);
        Assert.Equal(DeviceService.ErrorNameTaken, (await _service.CreateGroupAsync(_admin, "Customer A", null, DeviceConsentPolicy.Ask, false)).ErrorKey);

        var group = Assert.Single(await _service.ListGroupsAsync());
        Assert.Equal("Customer A", group.Name);
        Assert.Equal(DeviceConsentPolicy.Notify, group.ConsentPolicy);
    }

    [Fact]
    public async Task CreateToken_ReturnsTokenOnce_StoresOnlyHash()
    {
        var groupId = await CreateGroupAsync();

        var token = Assert.IsType<CreatedToken>(await _service.CreateTokenAsync(_admin, groupId, "rollout", TimeSpan.FromDays(7), 5));

        Assert.Matches("^[A-Za-z0-9_-]{43}$", token.Token);
        await using var db = _database.CreateDbContext();
        var stored = await db.EnrollmentTokens.SingleAsync();
        Assert.Equal(SHA256.HashData(System.Text.Encoding.ASCII.GetBytes(token.Token)), stored.TokenHash);
        Assert.Equal(5, stored.MaxUses);
        Assert.All(await db.AuditEvents.Select(a => a.Details).ToListAsync(), details => Assert.DoesNotContain(token.Token, details, StringComparison.Ordinal));
    }

    [Fact]
    public async Task Enroll_ValidToken_CreatesActiveDevice_AndConsumesUse()
    {
        var groupId = await CreateGroupAsync();
        var token = (await _service.CreateTokenAsync(_admin, groupId, null, TimeSpan.FromDays(1), 1))!;

        var result = await _service.EnrollAsync(token.Token, PublicKey(), Info, Agent);

        Assert.Null(result.ErrorCode);
        Assert.Equal(DeviceStatus.Active, result.Status);
        var device = Assert.Single(await _service.ListDevicesAsync(_admin, isAdmin: true));
        Assert.Equal("PC-0815", device.Name);
        Assert.Equal("198.51.100.30", device.LastIp);

        // single use: a second device cannot use the same token
        using var otherKey = ECDsa.Create(ECCurve.NamedCurves.nistP256);
        var second = await _service.EnrollAsync(token.Token, otherKey.ExportSubjectPublicKeyInfo(), Info, Agent);
        Assert.Equal(ErrorCodes.AuthFailed, second.ErrorCode);
    }

    [Fact]
    public async Task Enroll_RepeatedWithTheSameKey_ReturnsTheSameDevice_WithoutAnotherUse()
    {
        var token = (await _service.CreateTokenAsync(_admin, await CreateGroupAsync(), null, TimeSpan.FromDays(7), 1))!;
        var first = await _service.EnrollAsync(token.Token, PublicKey(), Info, Agent);

        var repeated = await _service.EnrollAsync(token.Token, PublicKey(), Info, Agent); // the answer to the first got lost

        Assert.Equal(first, repeated);
        Assert.Single(await _service.ListDevicesAsync(_admin, isAdmin: true));
        await using (var db = _database.CreateDbContext())
        {
            Assert.Equal(1, (await db.EnrollmentTokens.SingleAsync()).Uses);
        }

        // Only right after the first attempt, and only with a genuine token.
        Assert.Equal(ErrorCodes.AuthFailed, (await _service.EnrollAsync("not-a-real-token", PublicKey(), Info, Agent)).ErrorCode);
        _time.Advance(DeviceService.EnrollmentRepeat);
        Assert.Equal(ErrorCodes.AuthFailed, (await _service.EnrollAsync(token.Token, PublicKey(), Info, Agent)).ErrorCode);
    }

    [Fact]
    public async Task Enroll_TwiceAtTheSameTimeWithTheSameKey_CreatesOneDevice()
    {
        var token = (await _service.CreateTokenAsync(_admin, await CreateGroupAsync(), null, TimeSpan.FromDays(1), 5))!;

        var key = PublicKey();

        var results = await Task.WhenAll(Enumerable.Range(0, 4).Select(_ => Task.Run(() => _service.EnrollAsync(token.Token, key, Info, Agent))));

        Assert.Single(results.Select(r => r.DeviceId).Distinct());
        Assert.Single(await _service.ListDevicesAsync(_admin, isAdmin: true));
        await using var db = _database.CreateDbContext();
        Assert.Equal(1, (await db.EnrollmentTokens.SingleAsync()).Uses);
    }

    [Fact]
    public async Task Enroll_ThatCannotStoreTheDevice_DoesNotUseUpTheToken()
    {
        var token = (await _service.CreateTokenAsync(_admin, await CreateGroupAsync(), null, TimeSpan.FromDays(1), 1))!;
        await using var db = _database.CreateDbContext();
        await db.Database.ExecuteSqlRawAsync("CREATE TRIGGER disk_full BEFORE INSERT ON Devices BEGIN SELECT RAISE(ABORT, 'disk full'); END");

        await Assert.ThrowsAnyAsync<Exception>(() => _service.EnrollAsync(token.Token, PublicKey(), Info, Agent));
        await db.Database.ExecuteSqlRawAsync("DROP TRIGGER disk_full");

        Assert.Null((await _service.EnrollAsync(token.Token, PublicKey(), Info, Agent)).ErrorCode);
    }

    [Fact]
    public async Task Enroll_GroupRequiresApproval_DeviceIsPending_UntilApproved()
    {
        var groupId = (await _service.CreateGroupAsync(_admin, "Strict", null, DeviceConsentPolicy.Ask, requireApproval: true)).Id!.Value;
        var token = (await _service.CreateTokenAsync(_admin, groupId, null, TimeSpan.FromDays(1), 1))!;

        var result = await _service.EnrollAsync(token.Token, PublicKey(), Info, Agent);

        Assert.Equal(DeviceStatus.PendingApproval, result.Status);
        Assert.Equal(DevicePermissions.None, await _service.GetPermissionsAsync(_admin, isAdmin: true, result.DeviceId!.Value));

        Assert.Null(await _service.ApproveAsync(_admin, result.DeviceId.Value));
        Assert.Equal(DevicePermissions.All, await _service.GetPermissionsAsync(_admin, isAdmin: true, result.DeviceId.Value));
    }

    [Fact]
    public async Task Enroll_AwaitingApproval_TellsTheAdmins_OncePerRollOut()
    {
        var outbox = new RecordingNotificationOutbox();
        using var service = new DeviceService(_database, _ipBans, _auditLog, _time, _sightings, notifications: outbox);
        var strict = (await service.CreateGroupAsync(_admin, "Strict", null, DeviceConsentPolicy.Ask, requireApproval: true)).Id!.Value;
        var open = (await service.CreateGroupAsync(_admin, "Open", null, DeviceConsentPolicy.Ask, requireApproval: false)).Id!.Value;
        var strictToken = (await service.CreateTokenAsync(_admin, strict, null, TimeSpan.FromDays(1), 10))!;
        var openToken = (await service.CreateTokenAsync(_admin, open, null, TimeSpan.FromDays(1), 10))!;

        await EnrollWithNewKeyAsync(service, openToken.Token, "OPEN-1"); // active right away: nothing to approve
        Assert.Empty(outbox.Items);

        // A roll-out: three devices within minutes – one e-mail.
        await EnrollWithNewKeyAsync(service, strictToken.Token, "PC-1");
        _time.Advance(TimeSpan.FromMinutes(2));
        await EnrollWithNewKeyAsync(service, strictToken.Token, "PC-2");
        await EnrollWithNewKeyAsync(service, strictToken.Token, "PC-3");
        var first = Assert.Single(outbox.Items);
        Assert.Equal("Mail_DeviceAwaitingApproval_Subject", first.SubjectKey);
        Assert.Equal("PC-1|Strict|1", string.Join('|', first.Arguments));

        // Later enrollments are mailed again, with all devices that are still waiting.
        _time.Advance(DeviceService.ApprovalNoticeInterval);
        await EnrollWithNewKeyAsync(service, strictToken.Token, "PC-4");
        Assert.Equal(2, outbox.Items.Count);
        Assert.Equal("PC-4|Strict|4", string.Join('|', outbox.Items.Last().Arguments));
    }

    [Fact]
    public async Task Enroll_MachineNameWithControlOrFormatCharacters_IsCleaned()
    {
        var groupId = await CreateGroupAsync();
        var token = (await _service.CreateTokenAsync(_admin, groupId, null, TimeSpan.FromDays(1), 1))!;

        // A line break (e-mail subject) and a right-to-left override ("PC-\u202Etxt.exe" shows as "PC-exe.txt").
        var info = Info with { MachineName = "PC-\r\nBcc: x\u202Etxt.exe", OsName = "Windows\u0000 11" };
        var result = await _service.EnrollAsync(token.Token, PublicKey(), info, Agent);

        await using var db = _database.CreateDbContext();
        var device = await db.Devices.SingleAsync(d => d.Id == result.DeviceId);
        Assert.Equal("PC-  Bcc: x txt.exe", device.Name);
        Assert.Equal("Windows  11", device.OsName);
    }

    private static async Task EnrollWithNewKeyAsync(DeviceService service, string token, string name)
    {
        using var key = ECDsa.Create(ECCurve.NamedCurves.nistP256);
        var result = await service.EnrollAsync(token, key.ExportSubjectPublicKeyInfo(), Info with { MachineName = name }, Agent);
        Assert.Null(result.ErrorCode);
    }

    [Theory]
    [InlineData("unknown")]
    [InlineData("empty")]
    public async Task Enroll_UnknownToken_FailsAndCountsAsFailure(string scenario)
    {
        _banOptions.MaxFailures = 1;
        var result = await _service.EnrollAsync(scenario == "empty" ? "" : "not-a-real-token", PublicKey(), Info, Agent);

        Assert.Equal(ErrorCodes.AuthFailed, result.ErrorCode);
        Assert.Empty(await _service.ListDevicesAsync(_admin, isAdmin: true));
        Assert.False(_ipBans.IsAllowed(Agent));
    }

    [Theory]
    [InlineData("expired")]
    [InlineData("revoked")]
    [InlineData("used up")]
    public async Task Enroll_GenuineTokenNoLongerValid_IsRefused_WithoutBanningTheAddress(string scenario)
    {
        // A deployment (Intune, GPO startup script) that still runs after its token was revoked or ran out: many devices
        // behind one office address. Counting them would ban the office – every installed agent and supporter there.
        var groupId = await CreateGroupAsync();
        var token = (await _service.CreateTokenAsync(_admin, groupId, null, TimeSpan.FromHours(1), 1))!;
        switch (scenario)
        {
            case "expired":
                _time.Advance(TimeSpan.FromHours(2));
                break;
            case "revoked":
                Assert.True(await _service.RevokeTokenAsync(_admin, token.Id));
                break;
            default:
                Assert.Null((await _service.EnrollAsync(token.Token, PublicKey(), Info, Agent)).ErrorCode); // the one use
                break;
        }

        _banOptions.MaxFailures = 1;
        for (var i = 0; i < 10; i++)
        {
            using var key = ECDsa.Create(ECCurve.NamedCurves.nistP256);
            var result = await _service.EnrollAsync(token.Token, key.ExportSubjectPublicKeyInfo(), Info with { MachineName = $"PC-{i}" }, Agent);
            Assert.Equal(ErrorCodes.AuthFailed, result.ErrorCode);
        }

        Assert.True(_ipBans.IsAllowed(Agent));
        Assert.Equal(scenario == "used up" ? 1 : 0, (await _service.ListDevicesAsync(_admin, isAdmin: true)).Count);
    }

    [Fact]
    public async Task Enroll_InvalidPublicKey_IsRejected()
    {
        var groupId = await CreateGroupAsync();
        var token = (await _service.CreateTokenAsync(_admin, groupId, null, TimeSpan.FromDays(1), 1))!;
        using var p384 = ECDsa.Create(ECCurve.NamedCurves.nistP384);

        Assert.Equal(ErrorCodes.AuthFailed, (await _service.EnrollAsync(token.Token, [1, 2, 3], Info, Agent)).ErrorCode);
        Assert.Equal(ErrorCodes.AuthFailed, (await _service.EnrollAsync(token.Token, p384.ExportSubjectPublicKeyInfo(), Info, Agent)).ErrorCode);

        // the token was not consumed by the rejected attempts
        Assert.Null((await _service.EnrollAsync(token.Token, PublicKey(), Info, Agent)).ErrorCode);
    }

    [Fact]
    public async Task Authenticate_ValidSignature_ReturnsFacts_AndUpdatesLastSeen()
    {
        var deviceId = await EnrollAsync();
        var nonce = RandomNumberGenerator.GetBytes(32);
        _time.Advance(TimeSpan.FromMinutes(5));

        var facts = await _service.AuthenticateAsync(deviceId, nonce, Sign(nonce), Info with { AgentVersion = "0.2.0" }, Agent);
        await _sightings.StoreAsync();

        Assert.NotNull(facts);
        Assert.Equal(DeviceConsentPolicy.Ask, facts.ConsentPolicy);
        var device = Assert.Single(await _service.ListDevicesAsync(_admin, isAdmin: true));
        Assert.Equal("0.2.0", device.AgentVersion);
        Assert.Equal(_time.GetUtcNow(), device.LastSeenAt);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task DisabledOrRemoved_IsTold_EvenIfTheAuditEntryFails(bool remove)
    {
        var deviceId = await EnrollAsync();
        using var service = new DeviceService(_database, _ipBans, new RefusingAuditLog(), _time, _sightings);
        var told = new List<Guid>();
        service.DeviceChanged += (_, e) => told.Add(e.DeviceId);

        await Assert.ThrowsAsync<InvalidOperationException>(
            () => remove ? service.RemoveAsync(_admin, deviceId) : service.SetDisabledAsync(_admin, deviceId, disabled: true));

        Assert.Equal([deviceId], told); // the change is stored: the relay must disconnect the device
        Assert.Equal(1, service.Changes);
    }

    private sealed class RefusingAuditLog : IAuditLog
    {
        public Task WriteAsync(AuditEntry entry, CancellationToken cancellationToken = default) => throw new InvalidOperationException("disk full");

        public Task<AuditVerificationResult> VerifyAsync(CancellationToken cancellationToken = default) => throw new NotSupportedException();

        public Task<int> PurgeBeforeAsync(DateTimeOffset cutoff, CancellationToken cancellationToken = default) => throw new NotSupportedException();
    }

    [Fact]
    public async Task Sightings_AreStoredTogether_AndKeepWhatIsNotReported()
    {
        var deviceId = await EnrollAsync();
        var nonce = RandomNumberGenerator.GetBytes(32);
        await _service.AuthenticateAsync(deviceId, nonce, Sign(nonce), new DeviceInfo(null, "windows", null, null, "0.3.0"), IPAddress.Parse("203.0.113.9"));
        _time.Advance(TimeSpan.FromHours(3));

        _service.MarkSeen(deviceId); // the end of the connection: neither address nor version
        _sightings.Add(deviceId, _time.GetUtcNow() - TimeSpan.FromMinutes(1)); // arrives late: the time does not go back
        await _sightings.StoreAsync();

        var device = Assert.Single(await _service.ListDevicesAsync(_admin, isAdmin: true));
        Assert.Equal(_time.GetUtcNow(), device.LastSeenAt);
        Assert.Equal("203.0.113.9", device.LastIp);
        Assert.Equal("0.3.0", device.AgentVersion);
        Assert.Equal(Info.OsName, device.OsName);
    }

    [Fact]
    public async Task Sightings_TheDatabaseRefuses_AreStoredTheNextTime()
    {
        var deviceId = await EnrollAsync();
        var refusing = new RefusingFactory(_database) { Refuse = true };
        var sightings = new DeviceSightings(refusing);
        using var service = new DeviceService(_database, _ipBans, _auditLog, _time, sightings);
        _time.Advance(TimeSpan.FromHours(1));
        service.MarkSeen(deviceId);

        await Assert.ThrowsAsync<InvalidOperationException>(() => sightings.StoreAsync());
        refusing.Refuse = false;
        await sightings.StoreAsync();

        Assert.Equal(_time.GetUtcNow(), Assert.Single(await _service.ListDevicesAsync(_admin, isAdmin: true)).LastSeenAt);
    }

    private sealed class RefusingFactory(IDbContextFactory<MkitsDbContext> inner) : IDbContextFactory<MkitsDbContext>
    {
        public bool Refuse { get; set; }

        public MkitsDbContext CreateDbContext() => Refuse ? throw new InvalidOperationException("database is locked") : inner.CreateDbContext();
    }

    [Fact]
    public async Task Authenticate_WrongKeyOrNonce_Fails()
    {
        var deviceId = await EnrollAsync();
        var nonce = RandomNumberGenerator.GetBytes(32);
        using var otherKey = ECDsa.Create(ECCurve.NamedCurves.nistP256);
        var foreign = otherKey.SignData(nonce, HashAlgorithmName.SHA256, DSASignatureFormat.IeeeP1363FixedFieldConcatenation);

        Assert.Null(await _service.AuthenticateAsync(deviceId, nonce, foreign, null, Agent));
        Assert.Null(await _service.AuthenticateAsync(deviceId, RandomNumberGenerator.GetBytes(32), Sign(nonce), null, Agent));
        Assert.Null(await _service.AuthenticateAsync(Guid.NewGuid(), nonce, Sign(nonce), null, Agent));
    }

    [Fact]
    public async Task Authenticate_DisabledDevice_Fails()
    {
        var deviceId = await EnrollAsync();
        Assert.Null(await _service.SetDisabledAsync(_admin, deviceId, disabled: true));
        var nonce = RandomNumberGenerator.GetBytes(32);

        Assert.Null(await _service.AuthenticateAsync(deviceId, nonce, Sign(nonce), null, Agent));
    }

    [Fact]
    public async Task Permissions_AreGrantedPerGroup_AndViewIsImplied()
    {
        var deviceId = await EnrollAsync();
        var groupId = (await _service.ListGroupsAsync())[0].Id;

        Assert.Empty(await _service.ListDevicesAsync(_supporter, isAdmin: false));
        Assert.Equal(DevicePermissions.None, await _service.GetPermissionsAsync(_supporter, isAdmin: false, deviceId));

        Assert.Null(await _service.SetPermissionAsync(_admin, groupId, _supporter, DevicePermissions.Control));

        Assert.Equal(DevicePermissions.View | DevicePermissions.Control, await _service.GetPermissionsAsync(_supporter, isAdmin: false, deviceId));
        Assert.Single(await _service.ListDevicesAsync(_supporter, isAdmin: false));

        Assert.Null(await _service.SetPermissionAsync(_admin, groupId, _supporter, DevicePermissions.None));
        Assert.Empty(await _service.ListPermissionsAsync(groupId));
        Assert.Equal(DevicePermissions.None, await _service.GetPermissionsAsync(_supporter, isAdmin: false, deviceId));
    }

    [Fact]
    public async Task Permissions_ShellAdmin_ImpliesShellAndView()
    {
        var deviceId = await EnrollAsync();
        var groupId = (await _service.ListGroupsAsync())[0].Id;

        Assert.Null(await _service.SetPermissionAsync(_admin, groupId, _supporter, DevicePermissions.ShellAdmin));

        Assert.Equal(DevicePermissions.View | DevicePermissions.Shell | DevicePermissions.ShellAdmin, await _service.GetPermissionsAsync(_supporter, isAdmin: false, deviceId));
        Assert.Equal(["view", "shell", "shell_admin"], DeviceService.PermissionNames(DevicePermissions.View | DevicePermissions.Shell | DevicePermissions.ShellAdmin));
    }

    [Fact]
    public async Task DeleteGroup_WithDevices_IsRefused_AfterMoveSucceeds()
    {
        var deviceId = await EnrollAsync();
        var first = (await _service.ListGroupsAsync())[0].Id;
        var second = (await _service.CreateGroupAsync(_admin, "Other", null, DeviceConsentPolicy.Silent, false)).Id!.Value;

        Assert.Equal(DeviceService.ErrorGroupNotEmpty, await _service.DeleteGroupAsync(_admin, first));
        Assert.Null(await _service.MoveAsync(_admin, deviceId, second));
        Assert.Null(await _service.DeleteGroupAsync(_admin, first));

        var facts = await _service.GetFactsAsync(deviceId);
        Assert.Equal(DeviceConsentPolicy.Silent, facts!.ConsentPolicy);
    }

    [Fact]
    public async Task Remove_DeletesDevice_AndAudits()
    {
        var deviceId = await EnrollAsync();

        Assert.Null(await _service.RemoveAsync(_admin, deviceId));

        Assert.Null(await _service.GetFactsAsync(deviceId));
        await using var db = _database.CreateDbContext();
        Assert.Contains(await db.AuditEvents.ToListAsync(), a => a.EventType == AuditEventTypes.DeviceRemoved && a.TargetId == deviceId.ToString());
        Assert.Contains(await db.AuditEvents.ToListAsync(), a => a.EventType == AuditEventTypes.DeviceEnrolled && a.ActorId == deviceId.ToString());
    }

    [Fact]
    public void IsValidP256Key_AcceptsOnlyP256Spki()
    {
        using var p384 = ECDsa.Create(ECCurve.NamedCurves.nistP384);
        using var rsa = RSA.Create(2048);

        Assert.True(DeviceService.IsValidP256Key(PublicKey()));
        Assert.False(DeviceService.IsValidP256Key(p384.ExportSubjectPublicKeyInfo()));
        Assert.False(DeviceService.IsValidP256Key(rsa.ExportSubjectPublicKeyInfo()));
        Assert.False(DeviceService.IsValidP256Key([.. PublicKey(), 0]));
        Assert.False(DeviceService.IsValidP256Key(null));
    }

    private byte[] PublicKey() => _deviceKey.ExportSubjectPublicKeyInfo();

    private byte[] Sign(byte[] data) => _deviceKey.SignData(data, HashAlgorithmName.SHA256, DSASignatureFormat.IeeeP1363FixedFieldConcatenation);

    private async Task<Guid> CreateGroupAsync() =>
        (await _service.CreateGroupAsync(_admin, "Customer A", null, DeviceConsentPolicy.Ask, false)).Id!.Value;

    private async Task<Guid> EnrollAsync()
    {
        var groupId = await CreateGroupAsync();
        var token = (await _service.CreateTokenAsync(_admin, groupId, null, TimeSpan.FromDays(1), 1))!;
        return (await _service.EnrollAsync(token.Token, PublicKey(), Info, Agent)).DeviceId!.Value;
    }

    private Guid AddUser(string userName, string displayName)
    {
        var user = new MkitsUser
        {
            Id = Guid.NewGuid(),
            UserName = userName,
            NormalizedUserName = userName.ToUpperInvariant(),
            DisplayName = displayName,
            SecurityStamp = Guid.NewGuid().ToString(),
        };
        using var db = _database.CreateDbContext();
        db.Users.Add(user);
        db.SaveChanges();
        return user.Id;
    }
}
