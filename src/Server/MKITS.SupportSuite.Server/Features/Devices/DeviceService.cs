// SPDX-License-Identifier: AGPL-3.0-only
// Copyright (C) MK-ITSolutions and contributors

using System.Net;
using System.Security.Cryptography;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging.Abstractions;
using MKITS.SupportSuite.Common.Protocol;
using MKITS.SupportSuite.Common.Text;
using MKITS.SupportSuite.Server.Features.Audit;
using MKITS.SupportSuite.Server.Features.Identity;
using MKITS.SupportSuite.Server.Features.IpBans;
using MKITS.SupportSuite.Server.Features.Notifications;
using MKITS.SupportSuite.Server.Features.Recordings;
using MKITS.SupportSuite.Server.Infrastructure.Data;
using MKITS.SupportSuite.Server.Infrastructure.Localization;

namespace MKITS.SupportSuite.Server.Features.Devices;

public sealed record GroupSummary(
    Guid Id, string Name, string? Description, DeviceConsentPolicy ConsentPolicy, bool RequireEnrollmentApproval, int DeviceCount,
    RecordingPolicy RecordingPolicy = RecordingPolicy.Off);

public sealed record GroupPermissionSummary(Guid UserId, string DisplayName, string UserName, DevicePermissions Permissions);

public sealed record TokenSummary(Guid Id, string? Label, DateTimeOffset CreatedAt, DateTimeOffset ExpiresAt, int Uses, int MaxUses, bool Revoked);

/// <summary>A new enrollment token; <see cref="Token"/> is shown once and never stored.</summary>
public sealed record CreatedToken(Guid Id, string Token, DateTimeOffset ExpiresAt);

public sealed record DeviceSummary(
    Guid Id, string Name, Guid GroupId, string GroupName, string Platform, string? OsName, string? OsVersion, string? AgentVersion,
    DeviceStatus Status, DateTimeOffset EnrolledAt, DateTimeOffset? LastSeenAt, string? LastIp, DevicePermissions Permissions,
    RecordingPolicy RecordingPolicy = RecordingPolicy.Off);

/// <summary>What the agent reports about itself.</summary>
public sealed record DeviceInfo(string? MachineName, string Platform, string? OsName, string? OsVersion, string? AgentVersion);

/// <summary>Result of an enrollment. <see cref="ErrorCode"/> is one of <see cref="ErrorCodes"/>.</summary>
public sealed record EnrollResult(Guid? DeviceId, DeviceStatus Status, string? ErrorCode);

/// <summary>Persisted facts the relay needs about a device.</summary>
public sealed record DeviceFacts(
    Guid Id, Guid GroupId, string Name, DeviceStatus Status, DeviceConsentPolicy ConsentPolicy, RecordingPolicy RecordingPolicy = RecordingPolicy.Off);

/// <summary>A device was disabled, removed or moved: live connections and sessions must be re-evaluated.</summary>
public sealed class DeviceChangedEventArgs(Guid deviceId) : EventArgs
{
    public Guid DeviceId { get; } = deviceId;
}

/// <summary>
/// Device groups, permissions, enrollment tokens and the device registry (ADR-0013, data-model.md).
/// Long-term device keys are ECDSA P-256; agents prove possession by signing the server's handshake nonce.
/// Callers (UI) enforce that only Admins manage groups, tokens and devices.
/// </summary>
public sealed partial class DeviceService(
    IDbContextFactory<MkitsDbContext> dbFactory,
    IpBanService ipBans,
    IAuditLog auditLog,
    TimeProvider timeProvider,
    DeviceSightings sightings,
    AccessChanges? accessChanges = null,
    IAdminNotificationOutbox? notifications = null,
    ILogger<DeviceService>? logger = null) : IDisposable
{
    private readonly ILogger _logger = (ILogger?)logger ?? NullLogger.Instance;

    /// <summary>Installed agents that were refused because their device does not exist here.</summary>
    public UnknownDevices Unknown { get; } = new(timeProvider);

    /// <summary>How long an enrollment repeated with the same key returns the device it already created.</summary>
    internal static readonly TimeSpan EnrollmentRepeat = TimeSpan.FromDays(1);

    /// <summary>At most one "awaiting approval" e-mail per interval: a roll-out enrolls many devices at once.</summary>
    internal static readonly TimeSpan ApprovalNoticeInterval = TimeSpan.FromMinutes(10);

    private long _lastApprovalNotice; // UTC ticks

    /// <summary>
    /// One enrollment at a time. The database allows no more anyway, but there the others would wait with a thread each:
    /// a roll-out to hundreds of devices would hold up the sessions that are running.
    /// </summary>
    private readonly SemaphoreSlim _enrollmentGate = new(1, 1);

    public void Dispose() => _enrollmentGate.Dispose();

    public const string ErrorNameRequired = "Devices_Error_NameRequired";
    public const string ErrorNameTaken = "Devices_Error_NameTaken";
    public const string ErrorGroupNotEmpty = "Devices_Error_GroupNotEmpty";
    public const string ErrorNotFound = "Devices_Error_NotFound";

    internal const int MaxNameLength = 100;

    /// <summary>
    /// Raised after a device was disabled, removed or moved, so the relay can end its sessions or disconnect it.
    /// Handlers must not block.
    /// </summary>
    public event EventHandler<DeviceChangedEventArgs>? DeviceChanged;

    private long _changes;

    /// <summary>
    /// How often <see cref="DeviceChanged"/> was raised. A device that is just connecting is not known to the handlers
    /// yet: if the number moved between reading its facts and registering it, the facts must be checked again.
    /// </summary>
    public long Changes => Interlocked.Read(ref _changes);

    private void RaiseDeviceChanged(Guid deviceId)
    {
        Interlocked.Increment(ref _changes);
        DeviceChanged?.Invoke(this, new DeviceChangedEventArgs(deviceId));
    }

    /// <summary>The permissions as wire names, e.g. <c>["view", "control"]</c>.</summary>
    public static IReadOnlyList<string> PermissionNames(DevicePermissions permissions) =>
        ChannelPermissions.ToNames((ViewerPermissions)(int)permissions);
    private const string P256Oid = "1.2.840.10045.3.1.7";

    // ------------------------------------------------------------------ groups

    public async Task<IReadOnlyList<GroupSummary>> ListGroupsAsync(CancellationToken cancellationToken = default)
    {
        await using var db = await dbFactory.CreateDbContextAsync(cancellationToken).ConfigureAwait(false);
        var groups = await db.DeviceGroups.AsNoTracking()
            .Select(g => new GroupSummary(g.Id, g.Name, g.Description, g.ConsentPolicy, g.RequireEnrollmentApproval, db.Devices.Count(d => d.GroupId == g.Id), g.RecordingPolicy))
            .ToListAsync(cancellationToken).ConfigureAwait(false);
        return groups.OrderBy(g => g.Name, NameOrder.Comparer).ToList();
    }

    /// <summary>Creates a group. Returns the new id, or an error resource key.</summary>
    public async Task<(Guid? Id, string? ErrorKey)> CreateGroupAsync(
        Guid actorId, string? name, string? description, DeviceConsentPolicy policy, bool requireApproval,
        RecordingPolicy recording = RecordingPolicy.Off, CancellationToken cancellationToken = default)
    {
        var cleanName = Clean(name, MaxNameLength);
        if (cleanName is null)
        {
            return (null, ErrorNameRequired);
        }

        await using var db = await dbFactory.CreateDbContextAsync(cancellationToken).ConfigureAwait(false);
        if (await db.DeviceGroups.AnyAsync(g => g.Name == cleanName, cancellationToken).ConfigureAwait(false))
        {
            return (null, ErrorNameTaken);
        }

        var group = new DeviceGroup
        {
            Id = Guid.CreateVersion7(timeProvider.GetUtcNow()),
            Name = cleanName,
            Description = Clean(description, 500),
            ConsentPolicy = Enum.IsDefined(policy) ? policy : DeviceConsentPolicy.Ask,
            RequireEnrollmentApproval = requireApproval,
            RecordingPolicy = Enum.IsDefined(recording) ? recording : RecordingPolicy.Off,
            CreatedAt = timeProvider.GetUtcNow(),
        };
        db.DeviceGroups.Add(group);
        await db.SaveChangesAsync(cancellationToken).ConfigureAwait(false);
        await AuditAsync(
            AuditEventTypes.GroupCreated, actorId, "group", group.Id,
            new() { ["name"] = group.Name, ["consent"] = group.ConsentPolicy.ToString(), ["recording"] = group.RecordingPolicy.ToString() }, cancellationToken).ConfigureAwait(false);
        return (group.Id, null);
    }

    public async Task<string?> UpdateGroupAsync(
        Guid actorId, Guid groupId, string? name, string? description, DeviceConsentPolicy policy, bool requireApproval,
        RecordingPolicy? recording = null, CancellationToken cancellationToken = default)
    {
        var cleanName = Clean(name, MaxNameLength);
        if (cleanName is null)
        {
            return ErrorNameRequired;
        }

        await using var db = await dbFactory.CreateDbContextAsync(cancellationToken).ConfigureAwait(false);
        var group = await db.DeviceGroups.FirstOrDefaultAsync(g => g.Id == groupId, cancellationToken).ConfigureAwait(false);
        if (group is null)
        {
            return ErrorNotFound;
        }

        if (await db.DeviceGroups.AnyAsync(g => g.Name == cleanName && g.Id != groupId, cancellationToken).ConfigureAwait(false))
        {
            return ErrorNameTaken;
        }

        group.Name = cleanName;
        group.Description = Clean(description, 500);
        group.ConsentPolicy = Enum.IsDefined(policy) ? policy : group.ConsentPolicy;
        group.RequireEnrollmentApproval = requireApproval;
        if (recording is { } newRecording && Enum.IsDefined(newRecording))
        {
            group.RecordingPolicy = newRecording;
        }

        await db.SaveChangesAsync(cancellationToken).ConfigureAwait(false);
        await AuditAsync(
            AuditEventTypes.GroupChanged, actorId, "group", groupId,
            new() { ["name"] = group.Name, ["consent"] = group.ConsentPolicy.ToString(), ["recording"] = group.RecordingPolicy.ToString() }, cancellationToken).ConfigureAwait(false);
        return null;
    }

    /// <summary>Deletes an empty group (with its tokens and permissions).</summary>
    public async Task<string?> DeleteGroupAsync(Guid actorId, Guid groupId, CancellationToken cancellationToken = default)
    {
        await using var db = await dbFactory.CreateDbContextAsync(cancellationToken).ConfigureAwait(false);
        var group = await db.DeviceGroups.FirstOrDefaultAsync(g => g.Id == groupId, cancellationToken).ConfigureAwait(false);
        if (group is null)
        {
            return ErrorNotFound;
        }

        if (await db.Devices.AnyAsync(d => d.GroupId == groupId, cancellationToken).ConfigureAwait(false))
        {
            return ErrorGroupNotEmpty;
        }

        await db.EnrollmentTokens.Where(t => t.GroupId == groupId).ExecuteDeleteAsync(cancellationToken).ConfigureAwait(false);
        await db.GroupAccess.Where(p => p.GroupId == groupId).ExecuteDeleteAsync(cancellationToken).ConfigureAwait(false);
        db.DeviceGroups.Remove(group);
        await db.SaveChangesAsync(cancellationToken).ConfigureAwait(false);
        await AuditAsync(AuditEventTypes.GroupDeleted, actorId, "group", groupId, new() { ["name"] = group.Name }, cancellationToken).ConfigureAwait(false);
        return null;
    }

    // ------------------------------------------------------------------ permissions

    public async Task<IReadOnlyList<GroupPermissionSummary>> ListPermissionsAsync(Guid groupId, CancellationToken cancellationToken = default)
    {
        await using var db = await dbFactory.CreateDbContextAsync(cancellationToken).ConfigureAwait(false);
        return await db.GroupAccess.AsNoTracking()
            .Where(p => p.GroupId == groupId)
            .Join(db.Users, p => p.UserId, u => u.Id, (p, u) => new { u.Id, u.DisplayName, u.UserName, p.Permissions })
            .OrderBy(r => r.DisplayName)
            .Select(r => new GroupPermissionSummary(r.Id, r.DisplayName, r.UserName ?? string.Empty, r.Permissions))
            .ToListAsync(cancellationToken).ConfigureAwait(false);
    }

    /// <summary>Sets a user's permissions for a group; <see cref="DevicePermissions.None"/> removes the access.</summary>
    public async Task<string?> SetPermissionAsync(Guid actorId, Guid groupId, Guid userId, DevicePermissions permissions, CancellationToken cancellationToken = default)
    {
        permissions &= DevicePermissions.All;
        if (permissions != DevicePermissions.None)
        {
            permissions |= DevicePermissions.View; // every other permission implies viewing
        }

        if (permissions.HasFlag(DevicePermissions.ShellAdmin))
        {
            permissions |= DevicePermissions.Shell; // an admin shell is a shell (the channel needs "shell")
        }

        await using var db = await dbFactory.CreateDbContextAsync(cancellationToken).ConfigureAwait(false);
        if (!await db.DeviceGroups.AnyAsync(g => g.Id == groupId, cancellationToken).ConfigureAwait(false)
            || !await db.Users.AnyAsync(u => u.Id == userId, cancellationToken).ConfigureAwait(false))
        {
            return ErrorNotFound;
        }

        var existing = await db.GroupAccess.FirstOrDefaultAsync(p => p.GroupId == groupId && p.UserId == userId, cancellationToken).ConfigureAwait(false);
        if (permissions == DevicePermissions.None)
        {
            if (existing is not null)
            {
                db.GroupAccess.Remove(existing);
            }
        }
        else if (existing is null)
        {
            db.GroupAccess.Add(new GroupAccess { GroupId = groupId, UserId = userId, Permissions = permissions });
        }
        else
        {
            existing.Permissions = permissions;
        }

        await db.SaveChangesAsync(cancellationToken).ConfigureAwait(false);
        accessChanges?.Notify(); // right after the commit: supporters in a session on the group's devices are checked again
        await AuditAsync(AuditEventTypes.GroupPermissionChanged, actorId, "group", groupId,
            new() { ["user"] = userId.ToString(), ["permissions"] = permissions.ToString() }, cancellationToken).ConfigureAwait(false);
        return null;
    }

    // ------------------------------------------------------------------ enrollment tokens

    public async Task<CreatedToken?> CreateTokenAsync(
        Guid actorId, Guid groupId, string? label, TimeSpan lifetime, int maxUses, CancellationToken cancellationToken = default)
    {
        await using var db = await dbFactory.CreateDbContextAsync(cancellationToken).ConfigureAwait(false);
        if (!await db.DeviceGroups.AnyAsync(g => g.Id == groupId, cancellationToken).ConfigureAwait(false))
        {
            return null;
        }

        var now = timeProvider.GetUtcNow();
        var token = Convert.ToBase64String(RandomNumberGenerator.GetBytes(32)).TrimEnd('=').Replace('+', '-').Replace('/', '_');
        var entity = new EnrollmentToken
        {
            Id = Guid.CreateVersion7(now),
            GroupId = groupId,
            TokenHash = SHA256.HashData(System.Text.Encoding.ASCII.GetBytes(token)),
            Label = Clean(label, 100),
            CreatedAt = now,
            ExpiresAt = now + TimeSpan.FromTicks(Math.Clamp(lifetime.Ticks, TimeSpan.FromHours(1).Ticks, TimeSpan.FromDays(365).Ticks)),
            MaxUses = Math.Clamp(maxUses, 1, 10_000),
            CreatedByUserId = actorId,
        };
        db.EnrollmentTokens.Add(entity);
        await db.SaveChangesAsync(cancellationToken).ConfigureAwait(false);
        await AuditAsync(AuditEventTypes.EnrollmentTokenCreated, actorId, "group", groupId,
            new() { ["token_id"] = entity.Id.ToString(), ["max_uses"] = entity.MaxUses.ToString(System.Globalization.CultureInfo.InvariantCulture) }, cancellationToken).ConfigureAwait(false);
        return new CreatedToken(entity.Id, token, entity.ExpiresAt);
    }

    public async Task<IReadOnlyList<TokenSummary>> ListTokensAsync(Guid groupId, CancellationToken cancellationToken = default)
    {
        await using var db = await dbFactory.CreateDbContextAsync(cancellationToken).ConfigureAwait(false);
        return await db.EnrollmentTokens.AsNoTracking()
            .Where(t => t.GroupId == groupId)
            .OrderByDescending(t => t.CreatedAt)
            .Select(t => new TokenSummary(t.Id, t.Label, t.CreatedAt, t.ExpiresAt, t.Uses, t.MaxUses, t.RevokedAt != null))
            .ToListAsync(cancellationToken).ConfigureAwait(false);
    }

    public async Task<bool> RevokeTokenAsync(Guid actorId, Guid tokenId, CancellationToken cancellationToken = default)
    {
        var now = timeProvider.GetUtcNow();
        await using var db = await dbFactory.CreateDbContextAsync(cancellationToken).ConfigureAwait(false);
        var token = await db.EnrollmentTokens.FirstOrDefaultAsync(t => t.Id == tokenId && t.RevokedAt == null, cancellationToken).ConfigureAwait(false);
        if (token is null)
        {
            return false;
        }

        token.RevokedAt = now;
        await db.SaveChangesAsync(cancellationToken).ConfigureAwait(false);
        await AuditAsync(AuditEventTypes.EnrollmentTokenRevoked, actorId, "group", token.GroupId, new() { ["token_id"] = tokenId.ToString() }, cancellationToken).ConfigureAwait(false);
        return true;
    }

    // ------------------------------------------------------------------ enrollment & device authentication

    /// <summary>
    /// Registers a new device with its public key. The token is consumed atomically (one use). Unknown tokens count
    /// as failures for the IP ban service. A genuine token that has expired, been revoked or used up is refused without
    /// counting: nobody guesses a 256-bit token, and a deployment that still runs after its token was revoked (Intune,
    /// a GPO startup script – as the admin guide advises) would otherwise ban the office's address after five devices,
    /// and with it every installed agent and supporter behind it.
    /// </summary>
    public async Task<EnrollResult> EnrollAsync(string? token, byte[] publicKey, DeviceInfo info, IPAddress? address, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(info);

        if (string.IsNullOrEmpty(token) || token.Length > 100)
        {
            await ipBans.RecordFailureAsync(address, FailureKinds.EnrollmentToken, cancellationToken).ConfigureAwait(false);
            return new EnrollResult(null, default, ErrorCodes.AuthFailed);
        }

        if (!IsValidP256Key(publicKey))
        {
            return new EnrollResult(null, default, ErrorCodes.AuthFailed);
        }

        var now = timeProvider.GetUtcNow();
        var hash = SHA256.HashData(System.Text.Encoding.ASCII.GetBytes(token));
        await using var db = await dbFactory.CreateDbContextAsync(cancellationToken).ConfigureAwait(false);
        var tokenEntity = await db.EnrollmentTokens.AsNoTracking()
            .FirstOrDefaultAsync(t => t.TokenHash == hash, cancellationToken).ConfigureAwait(false);
        if (tokenEntity is null)
        {
            await ipBans.RecordFailureAsync(address, FailureKinds.EnrollmentToken, cancellationToken).ConfigureAwait(false);
            return new EnrollResult(null, default, ErrorCodes.AuthFailed);
        }

        await _enrollmentGate.WaitAsync(cancellationToken).ConfigureAwait(false);
        Device device;
        DeviceGroup group;
        try
        {
            // One enrollment at a time (Serializable = BEGIN IMMEDIATE: the write lock before the first read), and all or nothing: a use is only
            // counted if the device is stored – the agent may disconnect at any moment.
            await using var transaction = await db.Database.BeginTransactionAsync(System.Data.IsolationLevel.Serializable, cancellationToken).ConfigureAwait(false);

            // The agent did not get the answer to its first attempt (the connection broke) and asks again with the same key.
            var repeatedSince = now - EnrollmentRepeat;
            var earlier = await db.Devices.AsNoTracking()
                .Where(d => d.PublicKey == publicKey && d.GroupId == tokenEntity.GroupId && d.EnrolledAt > repeatedSince)
                .Select(d => new { d.Id, d.Status })
                .FirstOrDefaultAsync(cancellationToken).ConfigureAwait(false);
            if (earlier is not null)
            {
                return new EnrollResult(earlier.Id, earlier.Status, null);
            }

            // Consume one use atomically (two agents racing for the last use: only one wins).
            var consumed = await db.EnrollmentTokens
                .Where(t => t.Id == tokenEntity.Id && t.Uses < t.MaxUses && t.RevokedAt == null && t.ExpiresAt > now)
                .ExecuteUpdateAsync(u => u.SetProperty(t => t.Uses, t => t.Uses + 1), cancellationToken).ConfigureAwait(false) == 1;
            string? refusal = null;
            if (!consumed)
            {
                // Read again for the log: the token may have been revoked since the first read.
                var current = await db.EnrollmentTokens.AsNoTracking().Where(t => t.Id == tokenEntity.Id)
                    .Select(t => new { t.RevokedAt, t.ExpiresAt }).FirstOrDefaultAsync(cancellationToken).ConfigureAwait(false);
                refusal = current is null || current.RevokedAt is not null ? "revoked" : current.ExpiresAt <= now ? "expired" : "used up";
            }

            if (refusal is not null)
            {
                LogKnownTokenRefused(_logger, tokenEntity.Id, tokenEntity.GroupId, refusal, address);
                return new EnrollResult(null, default, ErrorCodes.AuthFailed);
            }

            group = await db.DeviceGroups.AsNoTracking().FirstAsync(g => g.Id == tokenEntity.GroupId, cancellationToken).ConfigureAwait(false);
            device = new Device
            {
                Id = Guid.CreateVersion7(now),
                GroupId = group.Id,
                Name = Clean(info.MachineName, MaxNameLength) ?? "device",
                Platform = Clean(info.Platform, 20) ?? "unknown",
                OsName = Clean(info.OsName, 100),
                OsVersion = Clean(info.OsVersion, 100),
                AgentVersion = Clean(info.AgentVersion, 50),
                PublicKey = publicKey,
                Status = group.RequireEnrollmentApproval ? DeviceStatus.PendingApproval : DeviceStatus.Active,
                EnrolledAt = now,
                LastSeenAt = now,
                LastIp = address is null ? null : IpNetworks.Normalize(address).ToString(),
            };
            db.Devices.Add(device);
            await db.SaveChangesAsync(cancellationToken).ConfigureAwait(false);
            await transaction.CommitAsync(cancellationToken).ConfigureAwait(false);
        }
        finally
        {
            _enrollmentGate.Release();
        }

        await auditLog.WriteAsync(new AuditEntry(
            AuditEventTypes.DeviceEnrolled, AuditActorType.Device, ActorId: device.Id.ToString(), Ip: device.LastIp,
            TargetType: "group", TargetId: group.Id.ToString(),
            Details: new Dictionary<string, string?> { ["name"] = device.Name, ["status"] = device.Status.ToString(), ["token_id"] = tokenEntity.Id.ToString() }),
            cancellationToken).ConfigureAwait(false);
        if (device.Status == DeviceStatus.PendingApproval)
        {
            await NotifyAwaitingApprovalAsync(db, device, group.Name, now, cancellationToken).ConfigureAwait(false);
        }

        return new EnrollResult(device.Id, device.Status, null);
    }

    /// <summary>
    /// Tells the Admins that a device waits for approval – at most once per <see cref="ApprovalNoticeInterval"/>, with
    /// the number of all waiting devices, so a roll-out of hundreds of devices sends one e-mail, not hundreds.
    /// </summary>
    private async Task NotifyAwaitingApprovalAsync(MkitsDbContext db, Device device, string groupName, DateTimeOffset now, CancellationToken cancellationToken)
    {
        var last = Interlocked.Read(ref _lastApprovalNotice);
        if (notifications is null || now.UtcTicks - last < ApprovalNoticeInterval.Ticks
            || Interlocked.CompareExchange(ref _lastApprovalNotice, now.UtcTicks, last) != last)
        {
            return;
        }

        var waiting = await db.Devices.CountAsync(d => d.Status == DeviceStatus.PendingApproval, cancellationToken).ConfigureAwait(false);
        notifications.Enqueue(AdminNotification.DeviceAwaitingApproval(device.Name, groupName, waiting));
    }

    /// <summary>
    /// Verifies the device's signature (ECDSA P-256 / SHA-256, IEEE P1363 r‖s) over the handshake nonce and updates
    /// what the device reports (<see cref="DeviceSightings"/>: a moment later). Returns <c>null</c> for unknown devices, bad signatures and disabled devices.
    /// </summary>
    public async Task<DeviceFacts?> AuthenticateAsync(
        Guid deviceId, byte[] nonce, byte[] signature, DeviceInfo? info, IPAddress? address, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(nonce);
        ArgumentNullException.ThrowIfNull(signature);

        await using var db = await dbFactory.CreateDbContextAsync(cancellationToken).ConfigureAwait(false);
        var device = await db.Devices.AsNoTracking()
            .Where(d => d.Id == deviceId)
            .Join(db.DeviceGroups, d => d.GroupId, g => g.Id, (d, g) => new { d.PublicKey, d.GroupId, d.Name, d.Status, g.ConsentPolicy })
            .FirstOrDefaultAsync(cancellationToken).ConfigureAwait(false);
        if (device is null)
        {
            // Not counted for the IP ban service: a removed device keeps retrying and would otherwise ban the
            // customer's whole network. Signatures cannot be guessed, so the count adds no protection here.
            Unknown.Add(new UnknownDevice(
                deviceId, Clean(info?.MachineName, MaxNameLength), Clean(info?.Platform, 20), Clean(info?.AgentVersion, 50), UnknownDevices.AddressText(address)));
            return null;
        }

        if (!Verify(device.PublicKey, nonce, signature))
        {
            await ipBans.RecordFailureAsync(address, FailureKinds.DeviceSignature, cancellationToken).ConfigureAwait(false);
            return null;
        }

        if (device.Status == DeviceStatus.Disabled)
        {
            return null;
        }

        sightings.Add(
            deviceId, timeProvider.GetUtcNow(), address is null ? null : IpNetworks.Normalize(address).ToString(),
            Clean(info?.OsName, 100), Clean(info?.OsVersion, 100), Clean(info?.AgentVersion, 50));
        return new DeviceFacts(deviceId, device.GroupId, device.Name, device.Status, device.ConsentPolicy);
    }

    /// <summary>
    /// Records that the device is or was connected until now – called while it is online and when its connection ends.
    /// Without it "last seen" stayed at the moment it connected: a device online for weeks and then switched off looked
    /// as if it had been gone for weeks.
    /// </summary>
    public void MarkSeen(Guid deviceId) => sightings.Add(deviceId, timeProvider.GetUtcNow());

    /// <summary>The enrolled public key (SPKI), e.g. for the viewer to verify the device's key exchange.</summary>
    public async Task<byte[]?> GetPublicKeyAsync(Guid deviceId, CancellationToken cancellationToken = default)
    {
        await using var db = await dbFactory.CreateDbContextAsync(cancellationToken).ConfigureAwait(false);
        return await db.Devices.AsNoTracking().Where(d => d.Id == deviceId).Select(d => d.PublicKey).FirstOrDefaultAsync(cancellationToken).ConfigureAwait(false);
    }

    public async Task<DeviceFacts?> GetFactsAsync(Guid deviceId, CancellationToken cancellationToken = default)
    {
        await using var db = await dbFactory.CreateDbContextAsync(cancellationToken).ConfigureAwait(false);
        return await db.Devices.AsNoTracking()
            .Where(d => d.Id == deviceId)
            .Join(db.DeviceGroups, d => d.GroupId, g => g.Id, (d, g) => new DeviceFacts(d.Id, d.GroupId, d.Name, d.Status, g.ConsentPolicy, g.RecordingPolicy))
            .FirstOrDefaultAsync(cancellationToken).ConfigureAwait(false);
    }

    // ------------------------------------------------------------------ registry

    /// <summary>Devices visible to the user: all for Admins, otherwise those of groups with a permission.</summary>
    public async Task<IReadOnlyList<DeviceSummary>> ListDevicesAsync(Guid userId, bool isAdmin, CancellationToken cancellationToken = default)
    {
        await using var db = await dbFactory.CreateDbContextAsync(cancellationToken).ConfigureAwait(false);
        var rows = await db.Devices.AsNoTracking()
            .Join(db.DeviceGroups, d => d.GroupId, g => g.Id, (d, g) => new { Device = d, GroupName = g.Name, g.RecordingPolicy })
            .ToListAsync(cancellationToken).ConfigureAwait(false);

        Dictionary<Guid, DevicePermissions> permissions = isAdmin
            ? []
            : await db.GroupAccess.AsNoTracking().Where(p => p.UserId == userId)
                .ToDictionaryAsync(p => p.GroupId, p => p.Permissions, cancellationToken).ConfigureAwait(false);

        var order = NameOrder.Comparer;
        return rows
            .Select(r => (Row: r, Permissions: isAdmin ? DevicePermissions.All : permissions.GetValueOrDefault(r.Device.GroupId)))
            .Where(x => x.Permissions != DevicePermissions.None)
            .Select(x => new DeviceSummary(
                x.Row.Device.Id, x.Row.Device.Name, x.Row.Device.GroupId, x.Row.GroupName, x.Row.Device.Platform, x.Row.Device.OsName,
                x.Row.Device.OsVersion, x.Row.Device.AgentVersion, x.Row.Device.Status, x.Row.Device.EnrolledAt, x.Row.Device.LastSeenAt,
                x.Row.Device.LastIp, x.Permissions, x.Row.RecordingPolicy))
            .OrderBy(d => d.GroupName, order).ThenBy(d => d.Name, order).ThenBy(d => d.Id)
            .ToList();
    }

    /// <summary>The user's permissions on an active device (none for unknown, pending or disabled devices).</summary>
    public async Task<DevicePermissions> GetPermissionsAsync(Guid userId, bool isAdmin, Guid deviceId, CancellationToken cancellationToken = default)
    {
        await using var db = await dbFactory.CreateDbContextAsync(cancellationToken).ConfigureAwait(false);
        var device = await db.Devices.AsNoTracking().Where(d => d.Id == deviceId).Select(d => new { d.GroupId, d.Status }).FirstOrDefaultAsync(cancellationToken).ConfigureAwait(false);
        if (device is null || device.Status != DeviceStatus.Active)
        {
            return DevicePermissions.None;
        }

        if (isAdmin)
        {
            return DevicePermissions.All;
        }

        return await db.GroupAccess.AsNoTracking()
            .Where(p => p.UserId == userId && p.GroupId == device.GroupId)
            .Select(p => p.Permissions)
            .FirstOrDefaultAsync(cancellationToken).ConfigureAwait(false);
    }

    public Task<string?> ApproveAsync(Guid actorId, Guid deviceId, CancellationToken cancellationToken = default) =>
        ChangeAsync(actorId, deviceId, d => d.Status = d.Status == DeviceStatus.PendingApproval ? DeviceStatus.Active : d.Status, AuditEventTypes.DeviceApproved, cancellationToken);

    public Task<string?> SetDisabledAsync(Guid actorId, Guid deviceId, bool disabled, CancellationToken cancellationToken = default) =>
        ChangeAsync(actorId, deviceId, d => d.Status = disabled ? DeviceStatus.Disabled : DeviceStatus.Active,
            disabled ? AuditEventTypes.DeviceDisabled : AuditEventTypes.DeviceEnabled, cancellationToken);

    public Task<string?> RenameAsync(Guid actorId, Guid deviceId, string? name, CancellationToken cancellationToken = default)
    {
        var clean = Clean(name, MaxNameLength);
        return clean is null
            ? Task.FromResult<string?>(ErrorNameRequired)
            : ChangeAsync(actorId, deviceId, d => d.Name = clean, AuditEventTypes.DeviceChanged, cancellationToken);
    }

    public async Task<string?> MoveAsync(Guid actorId, Guid deviceId, Guid groupId, CancellationToken cancellationToken = default)
    {
        await using (var db = await dbFactory.CreateDbContextAsync(cancellationToken).ConfigureAwait(false))
        {
            if (!await db.DeviceGroups.AnyAsync(g => g.Id == groupId, cancellationToken).ConfigureAwait(false))
            {
                return ErrorNotFound;
            }
        }

        return await ChangeAsync(actorId, deviceId, d => d.GroupId = groupId, AuditEventTypes.DeviceChanged, cancellationToken).ConfigureAwait(false);
    }

    /// <summary>Removes the device; the agent must be enrolled again.</summary>
    public async Task<string?> RemoveAsync(Guid actorId, Guid deviceId, CancellationToken cancellationToken = default)
    {
        await using var db = await dbFactory.CreateDbContextAsync(cancellationToken).ConfigureAwait(false);
        var device = await db.Devices.FirstOrDefaultAsync(d => d.Id == deviceId, cancellationToken).ConfigureAwait(false);
        if (device is null)
        {
            return ErrorNotFound;
        }

        db.Devices.Remove(device);
        await db.SaveChangesAsync(cancellationToken).ConfigureAwait(false);
        RaiseDeviceChanged(deviceId); // right after the commit: also if the audit entry cannot be written
        await AuditAsync(AuditEventTypes.DeviceRemoved, actorId, "device", deviceId, new() { ["name"] = device.Name }, cancellationToken).ConfigureAwait(false);
        return null;
    }

    /// <summary>ECDSA P-256 public key as SubjectPublicKeyInfo.</summary>
    internal static bool IsValidP256Key(byte[]? spki)
    {
        if (spki is null || spki.Length is < 64 or > 200)
        {
            return false;
        }

        try
        {
            using var key = ECDsa.Create();
            key.ImportSubjectPublicKeyInfo(spki, out var read);
            return read == spki.Length && key.ExportParameters(false).Curve.Oid.Value == P256Oid;
        }
        catch (CryptographicException)
        {
            return false;
        }
    }

    internal static bool Verify(byte[] spki, byte[] data, byte[] signature)
    {
        if (signature.Length != 64 || data.Length is 0 or > 1024)
        {
            return false;
        }

        try
        {
            using var key = ECDsa.Create();
            key.ImportSubjectPublicKeyInfo(spki, out _);
            return key.VerifyData(data, signature, HashAlgorithmName.SHA256, DSASignatureFormat.IeeeP1363FixedFieldConcatenation);
        }
        catch (CryptographicException)
        {
            return false;
        }
    }

    private async Task<string?> ChangeAsync(Guid actorId, Guid deviceId, Action<Device> change, string auditType, CancellationToken cancellationToken)
    {
        await using var db = await dbFactory.CreateDbContextAsync(cancellationToken).ConfigureAwait(false);
        var device = await db.Devices.FirstOrDefaultAsync(d => d.Id == deviceId, cancellationToken).ConfigureAwait(false);
        if (device is null)
        {
            return ErrorNotFound;
        }

        var before = (device.Status, device.GroupId);
        var previousName = device.Name;
        change(device);
        await db.SaveChangesAsync(cancellationToken).ConfigureAwait(false);
        if (before != (device.Status, device.GroupId))
        {
            RaiseDeviceChanged(deviceId); // right after the commit: also if the audit entry cannot be written
        }

        var details = new Dictionary<string, string?> { ["name"] = device.Name, ["status"] = device.Status.ToString(), ["group"] = device.GroupId.ToString() };
        if (previousName != device.Name)
        {
            details["previousName"] = previousName;
        }

        await AuditAsync(auditType, actorId, "device", deviceId, details, cancellationToken).ConfigureAwait(false);
        return null;
    }

    private Task AuditAsync(string type, Guid actorId, string targetType, Guid targetId, Dictionary<string, string?> details, CancellationToken cancellationToken) =>
        auditLog.WriteAsync(new AuditEntry(type, AuditActorType.User, ActorId: actorId.ToString(), TargetType: targetType, TargetId: targetId.ToString(), Details: details), cancellationToken);

    /// <summary>Names and descriptions – from Admins and from agents – without control or format characters.</summary>
    private static string? Clean(string? value, int maxLength) => DisplayText.Clean(value, maxLength);

    [LoggerMessage(Level = LogLevel.Warning, Message = "Enrollment from {Address} refused: enrollment token {TokenId} of group {GroupId} is {Reason} – a deployment still uses it; create a new token if more devices should enroll")]
    private static partial void LogKnownTokenRefused(ILogger logger, Guid tokenId, Guid groupId, string reason, IPAddress? address);
}
