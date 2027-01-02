// SPDX-License-Identifier: AGPL-3.0-only
// Copyright (C) MK-ITSolutions and contributors

using System.Collections.Concurrent;
using System.Globalization;
using System.Net;
using System.Security.Cryptography;
using System.Text;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Options;
using MKITS.SupportSuite.Common.Protocol;
using MKITS.SupportSuite.Common.Sessions;
using MKITS.SupportSuite.Common.Text;
using MKITS.SupportSuite.Server.Features.Audit;
using MKITS.SupportSuite.Server.Features.Devices;
using MKITS.SupportSuite.Server.Features.Identity;
using MKITS.SupportSuite.Server.Features.IpBans;
using MKITS.SupportSuite.Server.Features.Recordings;
using MKITS.SupportSuite.Server.Infrastructure.Data;

namespace MKITS.SupportSuite.Server.Features.Sessions;

/// <summary>A freshly created ad-hoc session. <see cref="Code"/> exists only here – the database keeps its hash.</summary>
public sealed record CreatedSession(Guid SessionId, string Code, DateTimeOffset ExpiresAt);

/// <summary>Result of <see cref="SessionService.CreateAdHocAsync"/>: either a session or a resource key for the error.</summary>
public sealed record CreateSessionResult(CreatedSession? Session, string? ErrorKey);

/// <summary>Outcome of checking a code on the portal or redeeming it by an agent.</summary>
public enum CodeCheckResult
{
    Valid,
    Invalid,
    Expired,

    /// <summary>A client already connected with this code (the session runs, or ended less than a day ago).</summary>
    Used,
}

/// <summary>Result of <see cref="SessionService.RedeemCodeAsync"/>. <see cref="ErrorCode"/> is one of <see cref="ErrorCodes"/>.</summary>
public sealed record RedeemResult(Guid? SessionId, string? ErrorCode, string? OperatorName = null, bool Recorded = false);

/// <summary>Machine data reported by an ad-hoc agent (shown to the supporter).</summary>
public sealed record AgentInfo(string? MachineName, IPAddress? Address);

/// <summary>Raised after a session was ended in the database (by a supporter, an Admin or the system).</summary>
public sealed class SessionEndedEventArgs(Guid sessionId, string reason) : EventArgs
{
    public Guid SessionId { get; } = sessionId;

    public string Reason { get; } = reason;
}

/// <summary>Persisted facts about a session that the relay needs when a peer attaches.</summary>
public sealed record SessionFacts(Guid Id, SessionKind Kind, SessionStatus Status, Guid OwnerUserId, string? AgentMachineName, Guid? DeviceId = null, bool Recorded = false, string? CustomerLabel = null, DateTimeOffset? CreatedAt = null);

/// <summary>One row of the session list.</summary>
public sealed record SessionSummary(
    Guid Id,
    SessionKind Kind,
    SessionStatus Status,
    Guid OwnerUserId,
    string? OwnerDisplayName,
    string? CustomerLabel,
    string? AgentMachineName,
    DateTimeOffset CreatedAt,
    DateTimeOffset? CodeExpiresAt,
    DateTimeOffset? EndedAt,
    string? EndReason);

/// <summary>
/// Creates, redeems and ends support sessions (docs/session-lifecycle.md). Live connections are handled by the
/// relay (Phase 5B); this service owns the persisted state.
/// </summary>
public sealed class SessionService(
    IDbContextFactory<MkitsDbContext> dbFactory,
    IOptionsMonitor<SessionOptions> options,
    IpBanService ipBans,
    ViewerTicketStore viewerTickets,
    DeviceService devices,
    IAuditLog auditLog,
    TimeProvider timeProvider,
    IOptionsMonitor<RecordingOptions>? recordingOptions = null)
{
    public const string ErrorTooManyCodes = "Sessions_Error_TooManyCodes";
    public const string ErrorServerBusy = "Sessions_Error_ServerBusy";

    /// <summary>Expired codes are still recognized as "expired" (not "invalid") for this long, so customers get a helpful message.</summary>
    /// <summary>How long after its session ended an expired or used code is still recognized as such.</summary>
    private static readonly TimeSpan CodeMemory = TimeSpan.FromDays(1);

    private const int MaxLabelLength = 200;

    /// <summary>Ended, but not stored yet (the database failed): nobody may join such a session any more.</summary>
    private readonly ConcurrentDictionary<Guid, PendingEnd> _pendingEnds = new();

    private sealed record PendingEnd(Guid SessionId, string Reason, long BytesRelayed, AuditActorType ActorType, string? ActorId);

    /// <summary>
    /// Raised after a session ended, so live connections can be closed (the relay subscribes).
    /// Handlers must not block; they run on the caller's thread.
    /// </summary>
    public event EventHandler<SessionEndedEventArgs>? SessionEnded;

    /// <summary>Creates an ad-hoc session with a new code (WaitingForAgent).</summary>
    /// <param name="ownerUserId">The supporter.</param>
    /// <param name="customerLabel">Free text shown in the session list.</param>
    /// <param name="record">The supporter's choice when ad-hoc recording is <c>Optional</c>; ignored otherwise.</param>
    /// <param name="cancellationToken">Cancellation.</param>
    public async Task<CreateSessionResult> CreateAdHocAsync(Guid ownerUserId, string? customerLabel, bool record = false, CancellationToken cancellationToken = default)
    {
        var settings = options.CurrentValue;
        var now = timeProvider.GetUtcNow();

        await using var db = await dbFactory.CreateDbContextAsync(cancellationToken).ConfigureAwait(false);

        var openCodes = db.Sessions.Where(s => s.Status == SessionStatus.WaitingForAgent && s.CodeExpiresAt > now);
        if (await openCodes.CountAsync(s => s.OwnerUserId == ownerUserId, cancellationToken).ConfigureAwait(false) >= settings.MaxActiveCodesPerUser)
        {
            return new CreateSessionResult(null, ErrorTooManyCodes);
        }

        if (await openCodes.CountAsync(cancellationToken).ConfigureAwait(false) >= settings.MaxActiveCodes)
        {
            return new CreateSessionResult(null, ErrorServerBusy);
        }

        // Codes must be unique among the currently valid ones; with the enforced density (≤ 1 : 100,000) a retry is rare.
        string code;
        byte[] hash;
        var attempts = 0;
        do
        {
            code = GenerateCode(settings.CodeLength);
            hash = ComputeCodeHash(code);
            var candidate = hash;
            if (!await openCodes.AnyAsync(s => s.CodeHash == candidate, cancellationToken).ConfigureAwait(false))
            {
                break;
            }
        }
        while (++attempts < 10);

        var session = new SupportSession
        {
            Id = Guid.CreateVersion7(now),
            Kind = SessionKind.AdHoc,
            Status = SessionStatus.WaitingForAgent,
            CodeHash = hash,
            CodeExpiresAt = now + settings.CodeLifetime,
            OwnerUserId = ownerUserId,
            CustomerLabel = NormalizeLabel(customerLabel),
            Recorded = recordingOptions?.CurrentValue.AdHoc switch
            {
                RecordingPolicy.Required => true,
                RecordingPolicy.Optional => record,
                _ => false,
            },
            CreatedAt = now,
        };
        db.Sessions.Add(session);
        await db.SaveChangesAsync(cancellationToken).ConfigureAwait(false);

        await auditLog.WriteAsync(new AuditEntry(
            AuditEventTypes.SessionCreated, AuditActorType.User, ActorId: ownerUserId.ToString(),
            TargetType: "session", TargetId: session.Id.ToString(),
            Details: new Dictionary<string, string?> { ["kind"] = nameof(SessionKind.AdHoc), ["label"] = session.CustomerLabel, ["recorded"] = session.Recorded ? "true" : "false" }),
            cancellationToken).ConfigureAwait(false);

        return new CreateSessionResult(new CreatedSession(session.Id, code, session.CodeExpiresAt.Value), null);
    }

    /// <summary>
    /// Creates a session for a permanent device (no code). The relay attaches the device's connection right away;
    /// callers check the supporter's permission for the device first.
    /// </summary>
    /// <summary>Creates a session for a permanent device; <paramref name="recorded"/> follows the group's policy.</summary>
    public async Task<Guid> CreatePermanentAsync(Guid ownerUserId, Guid deviceId, string deviceName, bool recorded = false, CancellationToken cancellationToken = default)
    {
        var now = timeProvider.GetUtcNow();
        var session = new SupportSession
        {
            Id = Guid.CreateVersion7(now),
            Kind = SessionKind.Permanent,
            Status = SessionStatus.WaitingForAgent,
            OwnerUserId = ownerUserId,
            DeviceId = deviceId,
            AgentMachineName = DisplayText.Clean(deviceName, 100),
            Recorded = recorded,
            CreatedAt = now,
        };

        await using (var db = await dbFactory.CreateDbContextAsync(cancellationToken).ConfigureAwait(false))
        {
            db.Sessions.Add(session);
            await db.SaveChangesAsync(cancellationToken).ConfigureAwait(false);
        }

        await auditLog.WriteAsync(new AuditEntry(
            AuditEventTypes.SessionCreated, AuditActorType.User, ActorId: ownerUserId.ToString(),
            TargetType: "session", TargetId: session.Id.ToString(),
            Details: new Dictionary<string, string?> { ["kind"] = nameof(SessionKind.Permanent), ["device"] = deviceId.ToString() }),
            cancellationToken).ConfigureAwait(false);
        return session.Id;
    }

    /// <summary>
    /// Checks a code typed on the portal <b>without</b> consuming it. Unknown codes count as a failure for the
    /// IP ban service; malformed input as well (it can only come from guessing or typos).
    /// </summary>
    public async Task<CodeCheckResult> CheckCodeAsync(string? input, IPAddress? address, CancellationToken cancellationToken = default)
    {
        var result = await LookupAsync(input, cancellationToken).ConfigureAwait(false);
        if (result.Result == CodeCheckResult.Invalid)
        {
            await ipBans.RecordFailureAsync(address, FailureKinds.SessionCode, cancellationToken).ConfigureAwait(false);
        }

        return result.Result;
    }

    /// <summary>
    /// Consumes a code when an ad-hoc agent authenticates: the session moves to WaitingForViewer and the code
    /// can never be used again. Safe against two agents racing for the same code.
    /// </summary>
    public async Task<RedeemResult> RedeemCodeAsync(string? input, AgentInfo agent, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(agent);

        var lookup = await LookupAsync(input, cancellationToken).ConfigureAwait(false);
        if (lookup.Result != CodeCheckResult.Valid)
        {
            if (lookup.Result == CodeCheckResult.Invalid)
            {
                await ipBans.RecordFailureAsync(agent.Address, FailureKinds.SessionCode, cancellationToken).ConfigureAwait(false);
            }

            return new RedeemResult(null, lookup.Result switch
            {
                CodeCheckResult.Expired => ErrorCodes.CodeExpired,
                CodeCheckResult.Used => ErrorCodes.CodeUsed,
                _ => ErrorCodes.CodeInvalid,
            });
        }

        var now = timeProvider.GetUtcNow();
        var sessionId = lookup.SessionId!.Value;
        var machineName = DisplayText.Clean(agent.MachineName, 100); // reported by the customer's client: shown to supporters
        var ip = agent.Address is null ? null : IpNetworks.Normalize(agent.Address).ToString();

        // Everything that is only read comes before the code is used up.
        await using var db = await dbFactory.CreateDbContextAsync(cancellationToken).ConfigureAwait(false);
        var ownerName = await db.Users.Where(u => u.Id == lookup.OwnerUserId && !u.IsDisabled)
            .Select(u => u.DisplayName).FirstOrDefaultAsync(cancellationToken).ConfigureAwait(false);
        if (ownerName is null)
        {
            // Disabled or deleted, and the code was not revoked (that failed, or it was created at that very moment). A
            // genuine code: not counted as guessing.
            return new RedeemResult(null, ErrorCodes.CodeInvalid);
        }

        var updated = await db.Sessions
            .Where(s => s.Id == sessionId && s.Status == SessionStatus.WaitingForAgent && s.CodeHash != null && s.CodeExpiresAt > now)
            .ExecuteUpdateAsync(
                // The hash stays (the status makes the code unusable): a second start of the client learns "already used".
                update => update
                    .SetProperty(s => s.Status, SessionStatus.WaitingForViewer)
                    .SetProperty(s => s.AgentMachineName, machineName)
                    .SetProperty(s => s.AgentIp, ip),
                cancellationToken).ConfigureAwait(false);

        if (updated == 0)
        {
            // Changed since the lookup: another agent won the race (the client started twice), the code expired a
            // moment ago, or the supporter revoked it. Not counted as a failure – the code was valid a moment ago.
            var current = await LookupAsync(input, cancellationToken).ConfigureAwait(false);
            return new RedeemResult(null, current.Result switch
            {
                CodeCheckResult.Expired => ErrorCodes.CodeExpired,
                CodeCheckResult.Used => ErrorCodes.CodeUsed,
                _ => ErrorCodes.CodeInvalid,
            });
        }

        try
        {
            await auditLog.WriteAsync(new AuditEntry(
                AuditEventTypes.SessionAgentConnected, AuditActorType.Guest, Ip: ip,
                TargetType: "session", TargetId: sessionId.ToString(),
                Details: new Dictionary<string, string?> { ["machine"] = machineName }),
                cancellationToken).ConfigureAwait(false);
        }
        catch
        {
            // Nobody can use the code any more, and no client is in the session: it must not wait for a supporter.
            await EndReliablyAsync(sessionId, SessionEndReasons.ConnectionLost).ConfigureAwait(false);
            throw;
        }

        return new RedeemResult(sessionId, null, ownerName, lookup.Recorded);
    }

    /// <summary>
    /// Revokes the codes a supporter gave out and nobody has used yet: after the supporter was disabled or deleted, a
    /// customer would connect and wait for nobody.
    /// </summary>
    public async Task RevokeUnusedCodesAsync(Guid ownerUserId, Guid actorUserId, CancellationToken cancellationToken = default)
    {
        List<Guid> waiting;
        await using (var db = await dbFactory.CreateDbContextAsync(cancellationToken).ConfigureAwait(false))
        {
            waiting = await db.Sessions
                .Where(s => s.OwnerUserId == ownerUserId && s.Kind == SessionKind.AdHoc && s.Status == SessionStatus.WaitingForAgent)
                .Select(s => s.Id)
                .ToListAsync(cancellationToken).ConfigureAwait(false);
        }

        foreach (var sessionId in waiting)
        {
            await EndAsync(sessionId, actorUserId, actorIsAdmin: true, cancellationToken).ConfigureAwait(false);
        }
    }

    /// <summary>
    /// Ends a session (revoking an unused code is the same operation). Only the owner or an Admin may do this.
    /// Returns <c>false</c> if the session does not exist, is already ended or the actor is not allowed.
    /// </summary>
    public async Task<bool> EndAsync(Guid sessionId, Guid actorUserId, bool actorIsAdmin, CancellationToken cancellationToken = default)
    {
        await using var db = await dbFactory.CreateDbContextAsync(cancellationToken).ConfigureAwait(false);
        var session = await db.Sessions.FirstOrDefaultAsync(s => s.Id == sessionId, cancellationToken).ConfigureAwait(false);
        if (session is null || session.IsEnded || (session.OwnerUserId != actorUserId && !actorIsAdmin))
        {
            return false;
        }

        var reason = session.Status == SessionStatus.WaitingForAgent ? SessionEndReasons.Revoked : SessionEndReasons.EndedBySupporter;
        MarkEnded(session, reason, timeProvider.GetUtcNow());
        try
        {
            await db.SaveChangesAsync(cancellationToken).ConfigureAwait(false);
        }
        catch (Exception ex) when (DatabaseErrors.IsDatabaseProblem(ex))
        {
            // Allowed and wanted: the connections close now, storing is repeated (Entity Framework logged the error).
            _pendingEnds.TryAdd(session.Id, new PendingEnd(session.Id, reason, session.BytesRelayed, AuditActorType.User, actorUserId.ToString()));
            OnEnded(session);
            return true;
        }

        // Live connections are closed first: a failing audit entry must not keep a session running that is stored as ended.
        OnEnded(session);
        await WriteEndedAsync(session, AuditActorType.User, actorUserId.ToString(), cancellationToken).ConfigureAwait(false);
        return true;
    }

    /// <summary>
    /// Ends a session on behalf of the relay or the system (customer ended it, consent denied, timeouts …),
    /// storing the relayed byte count. Returns <c>false</c> if it was already ended.
    /// </summary>
    public async Task<bool> EndBySystemAsync(
        Guid sessionId, string reason, long bytesRelayed, AuditActorType actorType = AuditActorType.System, string? actorId = null,
        CancellationToken cancellationToken = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(reason);

        await using var db = await dbFactory.CreateDbContextAsync(cancellationToken).ConfigureAwait(false);
        var session = await db.Sessions.FirstOrDefaultAsync(s => s.Id == sessionId, cancellationToken).ConfigureAwait(false);
        if (session is null || session.IsEnded)
        {
            return false;
        }

        session.BytesRelayed = Math.Max(session.BytesRelayed, bytesRelayed);
        MarkEnded(session, reason, timeProvider.GetUtcNow());
        await db.SaveChangesAsync(cancellationToken).ConfigureAwait(false);

        OnEnded(session);
        await WriteEndedAsync(session, actorType, actorId, cancellationToken).ConfigureAwait(false);
        return true;
    }

    /// <summary>
    /// Like <see cref="EndBySystemAsync"/>, but the end is not lost if the database fails: it is kept and stored by
    /// <see cref="StorePendingEndsAsync"/>. Returns the problem in that case (for the log), otherwise <c>null</c>.
    /// </summary>
    public async Task<Exception?> EndReliablyAsync(
        Guid sessionId, string reason, long bytesRelayed = 0, AuditActorType actorType = AuditActorType.System, string? actorId = null)
    {
        try
        {
            await EndBySystemAsync(sessionId, reason, bytesRelayed, actorType, actorId, CancellationToken.None).ConfigureAwait(false);
            return null;
        }
        catch (Exception ex) when (DatabaseErrors.IsDatabaseProblem(ex))
        {
            _pendingEnds.TryAdd(sessionId, new PendingEnd(sessionId, reason, bytesRelayed, actorType, actorId));
            return ex;
        }
    }

    /// <summary>Stores the ends the database refused before. Called with every tick of the relay.</summary>
    public async Task StorePendingEndsAsync()
    {
        foreach (var end in _pendingEnds.Values)
        {
            try
            {
                await EndBySystemAsync(end.SessionId, end.Reason, end.BytesRelayed, end.ActorType, end.ActorId, CancellationToken.None).ConfigureAwait(false);
            }
            catch (Exception ex) when (DatabaseErrors.IsDatabaseProblem(ex))
            {
                return; // still not available (logged when it happened first): next time
            }

            _pendingEnds.TryRemove(end.SessionId, out _);
        }
    }

    /// <summary>
    /// Stores a state change reported by the relay. Moving to <see cref="SessionStatus.Active"/> sets
    /// <see cref="SupportSession.StartedAt"/> the first time. Ended sessions are never changed.
    /// </summary>
    public async Task UpdateStatusAsync(Guid sessionId, SessionStatus status, CancellationToken cancellationToken = default)
    {
        if (status == SessionStatus.Ended)
        {
            throw new ArgumentException("Use EndBySystemAsync to end a session.", nameof(status));
        }

        DateTimeOffset? startedAt = status == SessionStatus.Active ? timeProvider.GetUtcNow() : null;
        await using var db = await dbFactory.CreateDbContextAsync(cancellationToken).ConfigureAwait(false);
        await db.Sessions
            .Where(s => s.Id == sessionId && s.Status != SessionStatus.Ended)
            .ExecuteUpdateAsync(
                update => update
                    .SetProperty(s => s.Status, status)
                    .SetProperty(s => s.StartedAt, s => s.StartedAt ?? startedAt),
                cancellationToken).ConfigureAwait(false);
    }

    /// <summary>Facts for the relay, or <c>null</c> if the session does not exist.</summary>
    public async Task<SessionFacts?> GetFactsAsync(Guid sessionId, CancellationToken cancellationToken = default)
    {
        await using var db = await dbFactory.CreateDbContextAsync(cancellationToken).ConfigureAwait(false);
        var facts = await db.Sessions.AsNoTracking()
            .Where(s => s.Id == sessionId)
            .Select(s => new SessionFacts(s.Id, s.Kind, s.Status, s.OwnerUserId, s.AgentMachineName, s.DeviceId, s.Recorded, s.CustomerLabel, s.CreatedAt))
            .FirstOrDefaultAsync(cancellationToken).ConfigureAwait(false);
        return facts is not null && _pendingEnds.ContainsKey(sessionId) ? facts with { Status = SessionStatus.Ended } : facts;
    }

    /// <summary>Display name of a user (shown to the customer), or <c>null</c> if the user is unknown or disabled.</summary>
    public async Task<string?> GetActiveUserDisplayNameAsync(Guid userId, CancellationToken cancellationToken = default)
    {
        await using var db = await dbFactory.CreateDbContextAsync(cancellationToken).ConfigureAwait(false);
        return await db.Users.AsNoTracking()
            .Where(u => u.Id == userId && !u.IsDisabled)
            .Select(u => u.DisplayName)
            .FirstOrDefaultAsync(cancellationToken).ConfigureAwait(false);
    }

    /// <summary>
    /// Issues a one-time ticket that lets the browser or desktop viewer join the session over the WebSocket.
    /// Returns <c>null</c> if the user may not join.
    /// </summary>
    /// <param name="sessionId">The session to join.</param>
    /// <param name="userId">The supporter.</param>
    /// <param name="userIsAdmin">Whether the supporter is an Admin (may join every session).</param>
    /// <param name="login">The login the ticket is for: it is worth nothing once that login ended. Without one it ends with the user's current logins.</param>
    /// <param name="cancellationToken">Cancellation.</param>
    public async Task<string?> IssueViewerTicketAsync(
        Guid sessionId, Guid userId, bool userIsAdmin, LoginReference? login = null, CancellationToken cancellationToken = default)
    {
        await using var db = await dbFactory.CreateDbContextAsync(cancellationToken).ConfigureAwait(false);
        var session = await db.Sessions.AsNoTracking().FirstOrDefaultAsync(s => s.Id == sessionId, cancellationToken).ConfigureAwait(false);

        if (session is null || session.IsEnded)
        {
            return null;
        }

        var permissions = await PermissionsAsync(session, userId, userIsAdmin, cancellationToken).ConfigureAwait(false);
        if (permissions == DevicePermissions.None)
        {
            return null;
        }

        if (login is null)
        {
            var stamp = await db.Users.Where(u => u.Id == userId).Select(u => u.SecurityStamp).FirstOrDefaultAsync(cancellationToken).ConfigureAwait(false);
            login = stamp is null ? null : new LoginReference(stamp, null);
        }

        return viewerTickets.Issue(sessionId, userId, options.CurrentValue.ViewerTicketLifetime, permissions, login);
    }

    /// <summary>
    /// Whether the user's logins of that time are still valid: the security stamp is the same. Logging out a single login
    /// is not stored here (<see cref="RevokedLogins"/>).
    /// </summary>
    public async Task<bool> IsLoginCurrentAsync(Guid userId, LoginReference? login, CancellationToken cancellationToken = default)
    {
        if (login is null)
        {
            return false;
        }

        await using var db = await dbFactory.CreateDbContextAsync(cancellationToken).ConfigureAwait(false);
        return await db.Users.AnyAsync(u => u.Id == userId && !u.IsDisabled && u.SecurityStamp == login.SecurityStamp, cancellationToken).ConfigureAwait(false);
    }

    /// <summary>
    /// What the user may do in the session now: <see cref="DevicePermissions.None"/> if the user is disabled or gone, or
    /// the session ended. The same rules as for a ticket, with the role read from the database (a viewer's permissions are
    /// fixed when it joins; this checks them again after an Admin changed access).
    /// </summary>
    public async Task<DevicePermissions> GetViewerPermissionsAsync(Guid sessionId, Guid userId, CancellationToken cancellationToken = default)
    {
        await using var db = await dbFactory.CreateDbContextAsync(cancellationToken).ConfigureAwait(false);
        var session = await db.Sessions.AsNoTracking().FirstOrDefaultAsync(s => s.Id == sessionId, cancellationToken).ConfigureAwait(false);
        if (session is null || session.IsEnded || !await db.Users.AnyAsync(u => u.Id == userId && !u.IsDisabled, cancellationToken).ConfigureAwait(false))
        {
            return DevicePermissions.None;
        }

        var isAdmin = await db.UserRoles
            .Join(db.Roles, ur => ur.RoleId, r => r.Id, (ur, r) => new { ur.UserId, r.Name })
            .AnyAsync(x => x.UserId == userId && x.Name == Roles.Admin, cancellationToken).ConfigureAwait(false);
        return await PermissionsAsync(session, userId, isAdmin, cancellationToken).ConfigureAwait(false);
    }

    // Ad-hoc: owner or Admin with all rights. Permanent: everyone with a permission on the device's group, limited to
    // that permission (enforced per channel by the relay).
    private async Task<DevicePermissions> PermissionsAsync(SupportSession session, Guid userId, bool userIsAdmin, CancellationToken cancellationToken) =>
        session.Kind == SessionKind.Permanent && session.DeviceId is { } deviceId
            ? await devices.GetPermissionsAsync(userId, userIsAdmin, deviceId, cancellationToken).ConfigureAwait(false)
            : session.OwnerUserId == userId || userIsAdmin ? DevicePermissions.All : DevicePermissions.None;

    /// <summary>Sessions for the supporter list, newest first. <paramref name="ownerUserId"/> = <c>null</c> lists everyone's (Admins).</summary>
    public async Task<IReadOnlyList<SessionSummary>> ListAsync(Guid? ownerUserId, bool includeEnded, int maxCount = 100, CancellationToken cancellationToken = default)
    {
        var since = timeProvider.GetUtcNow() - TimeSpan.FromDays(7);

        await using var db = await dbFactory.CreateDbContextAsync(cancellationToken).ConfigureAwait(false);
        var query = db.Sessions.AsNoTracking();
        if (ownerUserId is { } owner)
        {
            query = query.Where(s => s.OwnerUserId == owner);
        }

        query = includeEnded
            ? query.Where(s => s.Status != SessionStatus.Ended || s.EndedAt > since)
            : query.Where(s => s.Status != SessionStatus.Ended);

        var newest = query.OrderByDescending(s => s.CreatedAt).Take(Math.Clamp(maxCount, 1, 500));
        var rows = await (
            from session in newest
            join u in db.Users on session.OwnerUserId equals u.Id into owners
            from user in owners.DefaultIfEmpty() // deleted meanwhile
            orderby session.CreatedAt descending
            select new { Session = session, DisplayName = (string?)user.DisplayName })
            .ToListAsync(cancellationToken).ConfigureAwait(false);

        return rows.Select(r => new SessionSummary(
            r.Session.Id, r.Session.Kind, r.Session.Status, r.Session.OwnerUserId, r.DisplayName, r.Session.CustomerLabel,
            r.Session.AgentMachineName, r.Session.CreatedAt, r.Session.CodeExpiresAt, r.Session.EndedAt, r.Session.EndReason)).ToList();
    }

    /// <summary>
    /// Ends sessions whose code expired or that exceeded the maximum duration. Called periodically.
    /// </summary>
    public async Task<int> ExpireAsync(CancellationToken cancellationToken = default)
    {
        var now = timeProvider.GetUtcNow();
        var maxStart = now - options.CurrentValue.MaxDuration;

        await using var db = await dbFactory.CreateDbContextAsync(cancellationToken).ConfigureAwait(false);
        var due = await db.Sessions
            .Where(s => (s.Status == SessionStatus.WaitingForAgent && s.CodeExpiresAt <= now)
                || (s.Status != SessionStatus.Ended && s.CreatedAt <= maxStart))
            .Take(500)
            .ToListAsync(cancellationToken).ConfigureAwait(false);

        foreach (var session in due)
        {
            MarkEnded(session, session.Status == SessionStatus.WaitingForAgent && session.CodeExpiresAt <= now
                ? SessionEndReasons.CodeExpired
                : SessionEndReasons.MaxDurationReached, now);
        }

        await db.SaveChangesAsync(cancellationToken).ConfigureAwait(false);

        // All of them before the first audit entry: they are stored as ended, so no later pass would find them again.
        due.ForEach(OnEnded);
        foreach (var session in due)
        {
            await WriteEndedAsync(session, AuditActorType.System, null, cancellationToken).ConfigureAwait(false);
        }

        return due.Count;
    }

    /// <summary>
    /// After a restart no connection survives: sessions that had a connected agent are ended.
    /// Sessions still waiting for an agent keep their code.
    /// </summary>
    public async Task<int> EndInterruptedSessionsAsync(CancellationToken cancellationToken = default)
    {
        var now = timeProvider.GetUtcNow();

        await using var db = await dbFactory.CreateDbContextAsync(cancellationToken).ConfigureAwait(false);
        var interrupted = await db.Sessions
            .Where(s => s.Status != SessionStatus.Ended && s.Status != SessionStatus.WaitingForAgent)
            .ToListAsync(cancellationToken).ConfigureAwait(false);

        foreach (var session in interrupted)
        {
            MarkEnded(session, SessionEndReasons.ServerRestart, now);
        }

        await db.SaveChangesAsync(cancellationToken).ConfigureAwait(false);

        foreach (var session in interrupted)
        {
            await WriteEndedAsync(session, AuditActorType.System, null, cancellationToken).ConfigureAwait(false);
        }

        return interrupted.Count;
    }

    /// <summary>SHA-256 over the normalized digits (docs/session-lifecycle.md §2).</summary>
    internal static byte[] ComputeCodeHash(string normalizedCode) => SHA256.HashData(Encoding.ASCII.GetBytes(normalizedCode));

    internal static string GenerateCode(int length)
    {
        Span<char> digits = stackalloc char[length];
        for (var i = 0; i < length; i++)
        {
            digits[i] = (char)('0' + RandomNumberGenerator.GetInt32(10));
        }

        return new string(digits);
    }

    private async Task<(CodeCheckResult Result, Guid? SessionId, Guid OwnerUserId, bool Recorded)> LookupAsync(string? input, CancellationToken cancellationToken)
    {
        var code = SessionCodeFormat.Normalize(input);
        if (code is null || code.Length != options.CurrentValue.CodeLength)
        {
            return (CodeCheckResult.Invalid, null, Guid.Empty, false);
        }

        var hash = ComputeCodeHash(code);
        var now = timeProvider.GetUtcNow();
        var endedSince = now - CodeMemory;

        // Hashes are kept only for codes that are open, used (until a day after the session) or expired (a day).
        await using var db = await dbFactory.CreateDbContextAsync(cancellationToken).ConfigureAwait(false);
        var match = await db.Sessions.AsNoTracking()
            .Where(s => s.CodeHash == hash && (s.Status != SessionStatus.Ended || s.EndedAt > endedSince))
            .OrderByDescending(s => s.CreatedAt)
            .Select(s => new { s.Id, s.Status, s.EndReason, s.CodeExpiresAt, s.OwnerUserId, s.Recorded })
            .FirstOrDefaultAsync(cancellationToken).ConfigureAwait(false);

        if (match is null)
        {
            return (CodeCheckResult.Invalid, null, Guid.Empty, false);
        }

        CodeCheckResult result;
        if (_pendingEnds.ContainsKey(match.Id))
        {
            result = CodeCheckResult.Used; // ended a moment ago; not "invalid", which would count towards an IP ban
        }
        else if (match.Status == SessionStatus.WaitingForAgent)
        {
            result = match.CodeExpiresAt > now ? CodeCheckResult.Valid : CodeCheckResult.Expired;
        }
        else
        {
            result = match.EndReason == SessionEndReasons.CodeExpired ? CodeCheckResult.Expired : CodeCheckResult.Used;
        }

        return (result, match.Id, match.OwnerUserId, match.Recorded);
    }

    private void OnEnded(SupportSession session) =>
        SessionEnded?.Invoke(this, new SessionEndedEventArgs(session.Id, session.EndReason ?? string.Empty));

    private static void MarkEnded(SupportSession session, string reason, DateTimeOffset now)
    {
        // Only an ad-hoc session that a client joined has left WaitingForAgent with its hash (permanent ones have none).
        var used = session.Status is not (SessionStatus.WaitingForAgent or SessionStatus.Ended);
        session.Status = SessionStatus.Ended;
        session.EndReason = reason;
        session.EndedAt = now;

        // Keep the hash of expired and used codes for a day (a friendly "expired" or "already used" instead of
        // "invalid", which counts toward an IP ban); forget revoked ones immediately.
        if (reason != SessionEndReasons.CodeExpired && !used)
        {
            session.CodeHash = null;
        }
    }

    private Task WriteEndedAsync(SupportSession session, AuditActorType actorType, string? actorId, CancellationToken cancellationToken)
    {
        var duration = session.StartedAt is { } started && session.EndedAt is { } ended ? ended - started : (TimeSpan?)null;
        return auditLog.WriteAsync(new AuditEntry(
            AuditEventTypes.SessionEnded, actorType, ActorId: actorId,
            TargetType: "session", TargetId: session.Id.ToString(),
            Details: new Dictionary<string, string?>
            {
                ["reason"] = session.EndReason,
                ["duration_seconds"] = duration?.TotalSeconds.ToString("F0", CultureInfo.InvariantCulture),
                ["bytes_relayed"] = session.BytesRelayed.ToString(CultureInfo.InvariantCulture),
            }),
            cancellationToken);
    }

    private static string? NormalizeLabel(string? label) => DisplayText.Clean(label, MaxLabelLength);
}
