// SPDX-License-Identifier: AGPL-3.0-only
// Copyright (C) MK-ITSolutions and contributors

using System.Collections.Concurrent;
using Google.Protobuf;
using Microsoft.Extensions.Options;
using MKITS.SupportSuite.Common.Protocol;
using MKITS.SupportSuite.Common.Protocol.V0;
using MKITS.SupportSuite.Common.Timing;
using MKITS.SupportSuite.Server.Features.Audit;
using MKITS.SupportSuite.Server.Features.Devices;
using MKITS.SupportSuite.Server.Features.Identity;
using MKITS.SupportSuite.Server.Features.Recordings;
using MKITS.SupportSuite.Server.Features.Sessions;
using MKITS.SupportSuite.Server.Infrastructure.Data;
using MKITS.SupportSuite.Server.Infrastructure.Monitoring;
using SessionOptions = MKITS.SupportSuite.Server.Features.Sessions.SessionOptions;
using SessionStatus = MKITS.SupportSuite.Server.Features.Sessions.SessionStatus;
using WireStatus = MKITS.SupportSuite.Common.Protocol.V0.SessionStatus;

namespace MKITS.SupportSuite.Server.Features.Relay;

/// <summary>Outcome of <see cref="SessionHub.ResumeViewerAsync"/>.</summary>
public enum ViewerResumeResult
{
    Resumed,

    /// <summary>Too late, or the supporter's access changed: a new ticket may still work.</summary>
    Unavailable,

    /// <summary>Nobody in this session ever had this token.</summary>
    UnknownToken,
}

/// <summary>
/// The session broker (docs/session-lifecycle.md §3, docs/protocol.md §4–5): attaches authenticated peers to
/// sessions, drives the state machine (consent, suspend/resume, timeouts), and routes session-plane frames.
/// It also keeps the presence of permanent devices, whose connection outlives their sessions.
/// The server never decrypts <c>SessionData</c>; it only reads the routing header – including the channel, which
/// is enough to enforce the viewers' permissions (the agent rejects payloads that do not match their channel).
/// </summary>
public sealed partial class SessionHub : IDisposable
{
    /// <summary>Upper limit of supporters watching one session.</summary>
    internal const int MaxViewersPerSession = 5;

    /// <summary>More lost connections in a row, while the agent was away as well, and the customer is asked again.</summary>
    private const int MaxPreviousIds = 10;

    internal static readonly TimeSpan HeartbeatInterval = TimeSpan.FromSeconds(30);
    internal static readonly TimeSpan HeartbeatTimeout = TimeSpan.FromSeconds(90);

    /// <summary>
    /// Longest time after which a supporter comes back without another consent question, whatever
    /// <see cref="SessionOptions.SuspendGracePeriod"/> says. Agents accept it for a little longer.
    /// </summary>
    internal static readonly TimeSpan MaxViewerResumePeriod = TimeSpan.FromMinutes(5);
    internal static readonly TimeSpan PresenceInterval = TimeSpan.FromMinutes(15);
    internal static readonly TimeSpan ViewerCheckInterval = TimeSpan.FromMinutes(1);

    private readonly ConcurrentDictionary<Guid, LiveSession> _sessions = new();
    private volatile bool _stopping;
    private readonly ConcurrentDictionary<string, LiveSession> _sessionByPeer = new(StringComparer.Ordinal);

    /// <summary>The connections of the online permanent devices; they stay open between sessions (idle presence).</summary>
    private readonly ConcurrentDictionary<Guid, PeerConnection> _devices = new();
    private readonly ConcurrentDictionary<string, Guid> _deviceByPeer = new(StringComparer.Ordinal);

    /// <summary>Serializes starting device sessions, so one device never gets two sessions at once.</summary>
    private readonly SemaphoreSlim _deviceSessionGate = new(1, 1);
    private readonly SessionService _sessionService;
    private readonly DeviceService _deviceService;
    private readonly IOptionsMonitor<SessionOptions> _options;
    private readonly RecordingKeyStore _recordingKeys;
    private readonly RecordingStore _recordings;
    private readonly IAuditLog _auditLog;
    private readonly TimeProvider _timeProvider;
    private readonly ILogger<SessionHub> _logger;
    private readonly RevokedLogins _revokedLogins;
    private readonly AccessChanges? _accessChanges;

    /// <summary>Checks after an Admin's change that failed (database): done again by <see cref="TickAsync"/>.</summary>
    private readonly ConcurrentDictionary<Guid, byte> _devicesToReevaluate = new();
    private volatile bool _recheckViewers;
    private DateTimeOffset _viewersRechecked;
    private DateTimeOffset _presenceRecorded;

    public SessionHub(
        SessionService sessionService, DeviceService deviceService, IOptionsMonitor<SessionOptions> options, IAuditLog auditLog,
        TimeProvider timeProvider, ILogger<SessionHub> logger, RecordingKeyStore recordingKeys, RecordingStore recordings,
        RevokedLogins revokedLogins,
        MkitsMetrics? metrics = null, AccessChanges? accessChanges = null)
    {
        _recordingKeys = recordingKeys;
        _recordings = recordings;
        _revokedLogins = revokedLogins;
        _sessionService = sessionService;
        _deviceService = deviceService;
        _options = options;
        _auditLog = auditLog;
        _timeProvider = timeProvider;
        _logger = logger;
        _sessionService.SessionEnded += OnSessionEndedInDatabase;
        _deviceService.DeviceChanged += OnDeviceChanged;
        _accessChanges = accessChanges;
        if (_accessChanges is not null)
        {
            _accessChanges.Changed += OnAccessChanged;
        }

        metrics?.ObserveHub(() => _sessions.Count, () => _devices.Count);
    }

    /// <summary>Number of sessions with at least one connected peer.</summary>
    public int LiveSessionCount => _sessions.Count;

    /// <summary>Live status of a session as seen by the relay (for tests and the supporter UI).</summary>
    public SessionStatus? GetLiveStatus(Guid sessionId) => _sessions.TryGetValue(sessionId, out var live) ? live.Status : null;

    /// <summary>Whether this connection is part of a live session.</summary>
    public bool IsInSession(PeerConnection peer)
    {
        ArgumentNullException.ThrowIfNull(peer);
        return _sessionByPeer.ContainsKey(peer.Id);
    }

    /// <summary>Whether the permanent device has a connection right now.</summary>
    public bool IsDeviceOnline(Guid deviceId) => _devices.ContainsKey(deviceId);

    /// <summary>The session the device is in (also while it is reconnecting), or <c>null</c> when it is idle.</summary>
    public Guid? GetDeviceSessionId(Guid deviceId) => FindDeviceSession(deviceId)?.Id;

    // ------------------------------------------------------------------ permanent devices

    /// <summary>
    /// Registers an authenticated permanent device (idle presence) and sends <c>AuthResult</c>. A previous connection
    /// of the same device is dropped. If the device was in a session that is still waiting for it (it lost its
    /// connection), it is bound to that session again – the signature proves it is the same device.
    /// </summary>
    public async Task<bool> AttachDeviceAsync(PeerConnection agent, DeviceFacts facts, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(agent);
        ArgumentNullException.ThrowIfNull(facts);
        if (RefuseWhileStopping(agent))
        {
            return false;
        }

        PeerConnection? previous;
        await _deviceSessionGate.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            _deviceByPeer[agent.Id] = facts.Id;
            previous = _devices.TryGetValue(facts.Id, out var old) ? old : null;
            _devices[facts.Id] = agent;
            agent.Send(new Frame { AuthResult = new AuthResult { Ok = true, PeerId = agent.Id } });
            LogDeviceOnline(_logger, facts.Id);

            if (FindDeviceSession(facts.Id) is { } live)
            {
                await live.Gate.WaitAsync(cancellationToken).ConfigureAwait(false);
                try
                {
                    if (!live.IsEnded)
                    {
                        if (live.Agent is { } stale)
                        {
                            _sessionByPeer.TryRemove(stale.Id, out _);
                            live.Agent = null;
                        }

                        await ConnectAgentLockedAsync(live, agent, resumed: true, sendAuthResult: false, cancellationToken).ConfigureAwait(false);
                    }
                }
                finally
                {
                    live.Gate.Release();
                }
            }
        }
        finally
        {
            _deviceSessionGate.Release();
        }

        if (previous is not null)
        {
            // Told why, so it does not reconnect at once: with two machines of the same identity (a cloned VM) they
            // would otherwise push each other out every second. Its frames are no longer routed (removed above).
            _deviceByPeer.TryRemove(previous.Id, out _);
            LogDeviceSuperseded(_logger, facts.Id, agent.RemoteAddress?.ToString(), previous.RemoteAddress?.ToString());
            previous.Send(ErrorFrame(ErrorCodes.Superseded, "this device connected again"));
            previous.Complete();
        }

        return true;
    }

    /// <summary>Whether the online device announced <paramref name="capability"/> (e.g. <c>recording.v0</c>).</summary>
    public bool DeviceSupports(Guid deviceId, string capability) =>
        _devices.TryGetValue(deviceId, out var device) && device.Capabilities.Contains(capability);

    /// <summary>
    /// Binds the online, idle device to a new permanent session created by <see cref="DeviceSessionLauncher"/>.
    /// Returns <c>false</c> if the device is offline, already in a session, or cannot record a recorded session.
    /// </summary>
    public async Task<bool> StartDeviceSessionAsync(Guid sessionId, Guid deviceId, string operatorName, CancellationToken cancellationToken)
    {
        if (_stopping)
        {
            return false;
        }

        var facts = await _sessionService.GetFactsAsync(sessionId, cancellationToken).ConfigureAwait(false);
        if (facts is null || facts.Status == SessionStatus.Ended)
        {
            return false;
        }

        await _deviceSessionGate.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            if (!_devices.TryGetValue(deviceId, out var device) || FindDeviceSession(deviceId) is not null
                || (facts.Recorded && !device.Capabilities.Contains(RecordingSetup.Capability)))
            {
                return false;
            }

            // Read now, not when the device connected, which may be weeks ago: an Admin who changed the group's consent
            // policy expects it to apply from the next session on. Inside the gate, which may have taken a while.
            if (await _deviceService.GetFactsAsync(deviceId, cancellationToken).ConfigureAwait(false) is not { Status: DeviceStatus.Active } current)
            {
                return false;
            }

            var live = new LiveSession(facts.Id, SessionKind.Permanent, facts.OwnerUserId, facts.Status, _timeProvider.GetSteadyTime())
            {
                DeviceId = deviceId,
                ConsentPolicy = current.ConsentPolicy,
                OperatorName = operatorName,
                Recording = facts.Recorded,
            };

            await live.Gate.WaitAsync(cancellationToken).ConfigureAwait(false);
            try
            {
                _sessions[live.Id] = live;
                await ConnectAgentLockedAsync(live, device, resumed: false, sendAuthResult: false, cancellationToken).ConfigureAwait(false);
            }
            finally
            {
                live.Gate.Release();
            }

            return true;
        }
        finally
        {
            _deviceSessionGate.Release();
        }
    }

    // ------------------------------------------------------------------ attach

    /// <summary>
    /// Binds an agent that just redeemed a code (or resumed) to its session and sends <c>AuthResult</c> and
    /// <c>SessionAssigned</c>. Pending viewers are asked for consent now.
    /// </summary>
    public async Task<bool> AttachAgentAsync(PeerConnection agent, Guid sessionId, string? operatorName, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(agent);
        if (RefuseWhileStopping(agent))
        {
            return false;
        }

        var facts = await _sessionService.GetFactsAsync(sessionId, cancellationToken).ConfigureAwait(false);
        if (facts is null || facts.Status == SessionStatus.Ended)
        {
            agent.Send(ErrorFrame(ErrorCodes.SessionEnded, "session ended"));
            return false;
        }

        var live = await EnterAdHocSessionAsync(facts, cancellationToken).ConfigureAwait(false);
        try
        {
            if (live.IsEnded || live.Agent is not null)
            {
                agent.Send(ErrorFrame(ErrorCodes.SessionEnded, "session not available"));
                return false;
            }

            // Decided when the session was created (ADR-0031); a recorded session needs an agent that can record.
            if (!live.WasStarted)
            {
                live.Recording = facts.Recorded;
            }

            if (live.Recording && !agent.Capabilities.Contains(RecordingSetup.Capability))
            {
                agent.Send(ErrorFrame(ErrorCodes.RecordingUnsupported, "this session must be recorded; update the client"));
                return false;
            }

            live.OperatorName = operatorName ?? live.OperatorName;
            await ConnectAgentLockedAsync(live, agent, resumed: false, sendAuthResult: true, cancellationToken).ConfigureAwait(false);
            return true;
        }
        finally
        {
            live.Gate.Release();
        }
    }

    /// <summary>Re-attaches an agent within the grace period using its one-time resume token.</summary>
    public async Task<bool> ResumeAgentAsync(PeerConnection agent, string? sessionId, string? token, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(agent);
        if (_stopping)
        {
            return false; // the endpoint answers "the server is stopping" (IsStopping) before it gets here
        }

        if (!Guid.TryParse(sessionId, out var id) || string.IsNullOrEmpty(token) || !_sessions.TryGetValue(id, out var live))
        {
            return false;
        }

        await live.Gate.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            if (live.Agent is { IsConfirmed: true })
            {
                live.AgentToken?.Confirm();
            }

            if (live.IsEnded || live.AgentToken is null || !live.AgentToken.Matches(token))
            {
                return false;
            }

            if (live.Agent is { } stale)
            {
                // The agent noticed the connection loss before the server did: the token proves it is the same
                // agent, so the old connection is dropped and replaced.
                _sessionByPeer.TryRemove(stale.Id, out _);
                live.Agent = null;
                stale.Abort();
            }
            else if (live.Status != SessionStatus.Suspended)
            {
                return false;
            }

            live.AgentToken = ResumeToken.Create(presented: token);
            await ConnectAgentLockedAsync(live, agent, resumed: true, sendAuthResult: true, cancellationToken).ConfigureAwait(false);
            return true;
        }
        finally
        {
            live.Gate.Release();
        }
    }

    /// <summary>Binds a supporter (redeemed viewer ticket) to the session.</summary>
    public async Task<bool> AttachViewerAsync(PeerConnection viewer, ViewerTicketGrant grant, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(viewer);
        ArgumentNullException.ThrowIfNull(grant);
        if (RefuseWhileStopping(viewer))
        {
            return false;
        }

        var facts = await _sessionService.GetFactsAsync(grant.SessionId, cancellationToken).ConfigureAwait(false);
        var displayName = await _sessionService.GetActiveUserDisplayNameAsync(grant.UserId, cancellationToken).ConfigureAwait(false);
        if (facts is null || facts.Status == SessionStatus.Ended)
        {
            viewer.Send(ErrorFrame(ErrorCodes.SessionEnded, "session ended"));
            return false;
        }

        if (displayName is null)
        {
            viewer.Send(ErrorFrame(ErrorCodes.AccessRevoked, "access withdrawn")); // disabled or deleted since the ticket
            return false;
        }

        // Permanent sessions exist live only while the device is bound to them (created by StartDeviceSessionAsync).
        LiveSession live;
        if (facts.Kind != SessionKind.Permanent)
        {
            live = await EnterAdHocSessionAsync(facts, cancellationToken).ConfigureAwait(false);
        }
        else if (_sessions.TryGetValue(grant.SessionId, out var existing))
        {
            live = existing;
            await live.Gate.WaitAsync(cancellationToken).ConfigureAwait(false);
        }
        else
        {
            viewer.Send(ErrorFrame(ErrorCodes.SessionEnded, "session ended"));
            return false;
        }

        try
        {
            if (live.IsEnded)
            {
                viewer.Send(ErrorFrame(ErrorCodes.SessionEnded, "session ended"));
                return false;
            }

            if (live.Viewers.Count >= MaxViewersPerSession)
            {
                viewer.Send(ErrorFrame(ErrorCodes.RateLimited, "too many viewers"));
                return false;
            }

            // The ticket holds the permissions of the moment it was issued (and the role from the cookie). Checked again
            // here, inside the gate: an access change committed before this check is seen; one committed after it is
            // followed by a recheck that waits for the gate and then finds this viewer (RecheckViewersAsync).
            if (await RefusalAsync(grant.SessionId, grant.UserId, grant.Permissions, grant.Login, cancellationToken).ConfigureAwait(false) is { } refusal)
            {
                viewer.Send(ErrorFrame(refusal, RefusalText(refusal)));
                return false;
            }

            var peer = new ViewerPeer(viewer, grant.UserId, displayName, grant.Permissions) { Login = grant.Login };
            live.Viewers[viewer.Id] = peer;
            _sessionByPeer[viewer.Id] = live;

            viewer.Send(new Frame { AuthResult = new AuthResult { Ok = true, PeerId = viewer.Id, ResumeToken = peer.Token.Take() } });
            viewer.Send(StateFrame(live, peer));

            await AuditAsync(live, AuditEventTypes.SessionViewerJoined, AuditActorType.User, grant.UserId.ToString(), viewer, cancellationToken).ConfigureAwait(false);

            if (live.Agent is { } agent && live.Status != SessionStatus.Suspended)
            {
                agent.Send(ViewerJoinedFrame(live, peer));
                await RequestConsentLockedAsync(live, peer, cancellationToken).ConfigureAwait(false);
            }

            return true;
        }
        finally
        {
            live.Gate.Release();
        }
    }

    /// <summary>
    /// Brings a supporter back whose connection was lost, without a new ticket and without asking the customer again.
    /// If the server has not noticed the loss yet, the old connection is dropped: it would keep the mouse and keyboard
    /// for up to 90 seconds, and nothing the supporter does would arrive. Access is checked as for a ticket.
    /// </summary>
    public async Task<ViewerResumeResult> ResumeViewerAsync(PeerConnection viewer, string? sessionId, string? token, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(viewer);
        if (!Guid.TryParse(sessionId, out var id) || string.IsNullOrEmpty(token))
        {
            return ViewerResumeResult.UnknownToken;
        }

        if (_stopping || !_sessions.TryGetValue(id, out var live))
        {
            return ViewerResumeResult.Unavailable;
        }

        await live.Gate.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            if (live.IsEnded || live.IsDiscarded)
            {
                return ViewerResumeResult.Unavailable;
            }

            var stale = live.Viewers.Values.FirstOrDefault(v => Owns(v, token));
            var departed = stale is null ? live.Departed.Find(d => Owns(d.Viewer, token)) : null;
            if ((stale ?? departed?.Viewer) is not { } before)
            {
                return ViewerResumeResult.UnknownToken;
            }

            // An Admin may have disabled the user or taken a permission since, or the login ended. A supporter who was renamed
            // meanwhile comes back under the name the customer was shown and agreed to.
            var others = live.Viewers.Count - (stale is null ? 0 : 1);
            if (others >= MaxViewersPerSession
                || (departed is not null && _timeProvider.GetSteadyTime() - departed.LeftAt > ViewerResumePeriod())
                || await RefusalAsync(live.Id, before.UserId, before.Permissions, before.Login, cancellationToken).ConfigureAwait(false) is not null)
            {
                return ViewerResumeResult.Unavailable;
            }

            var hadControl = departed?.HadControl ?? live.ControllerViewerId == before.Connection.Id;
            if (departed is not null)
            {
                live.Departed.Remove(departed);
            }
            else
            {
                live.Viewers.Remove(before.Connection.Id);
                _sessionByPeer.TryRemove(before.Connection.Id, out _);
                before.Connection.Abort();
                live.Agent?.Send(ViewerLeftFrame(live, before));
            }

            var keepsConsent = before.Consent == ViewerConsent.Granted && live.AgentKeepsConsent;
            var peer = new ViewerPeer(viewer, before.UserId, before.DisplayName, before.Permissions)
            {
                Login = before.Login,
                Token = ResumeToken.Create(presented: token),
                PreviousIds = [.. before.PreviousIds.Append(before.Connection.Id).TakeLast(MaxPreviousIds)],
                Consent = keepsConsent ? ViewerConsent.Granted : ViewerConsent.NotAsked,
                ConsentCarriedOver = keepsConsent,
            };
            live.Viewers[viewer.Id] = peer;
            _sessionByPeer[viewer.Id] = live;
            if (hadControl && peer.Consent == ViewerConsent.Granted)
            {
                live.ControllerViewerId = viewer.Id;
            }

            live.RefreshGrantedViewers();
            await AnnounceResumedViewerLockedAsync(live, peer, cancellationToken).ConfigureAwait(false);
            AnnounceParticipantsLocked(live);
            return ViewerResumeResult.Resumed;
        }
        finally
        {
            live.Gate.Release();
        }
    }

    private async Task AnnounceResumedViewerLockedAsync(LiveSession live, ViewerPeer peer, CancellationToken cancellationToken)
    {
        var viewer = peer.Connection;
        viewer.Send(new Frame { AuthResult = new AuthResult { Ok = true, PeerId = viewer.Id, ResumeToken = peer.Token.Take() } });
        await _auditLog.WriteAsync(new AuditEntry(
            AuditEventTypes.SessionViewerJoined, AuditActorType.User, ActorId: peer.UserId.ToString(), Ip: viewer.RemoteAddress?.ToString(),
            TargetType: "session", TargetId: live.WireId,
            Details: new Dictionary<string, string?> { ["resumed"] = "true" }), cancellationToken).ConfigureAwait(false);

        if (live.Agent is not { } agent || live.Status == SessionStatus.Suspended)
        {
            viewer.Send(StateFrame(live)); // the agent hears of this viewer when it is back
            return;
        }

        agent.Send(ViewerJoinedFrame(live, peer));
        if (peer.Consent != ViewerConsent.Granted)
        {
            viewer.Send(StateFrame(live, peer));
            await RequestConsentLockedAsync(live, peer, cancellationToken).ConfigureAwait(false);
        }
        else if (live.Status == SessionStatus.Active)
        {
            viewer.Send(StateFrame(live)); // "Active" starts the key exchange
        }
        else
        {
            await SetStatusLockedAsync(live, SessionStatus.Active, cancellationToken).ConfigureAwait(false);
        }
    }

    /// <summary>Whether <paramref name="token"/> is this viewer's; its first message makes the token before worthless.</summary>
    private static bool Owns(ViewerPeer viewer, string token)
    {
        if (viewer.Connection.IsConfirmed)
        {
            viewer.Token.Confirm();
        }

        return viewer.Token.Matches(token);
    }

    private TimeSpan ViewerResumePeriod()
    {
        var configured = _options.CurrentValue.SuspendGracePeriod;
        return configured < MaxViewerResumePeriod ? configured : MaxViewerResumePeriod;
    }

    /// <summary>
    /// The live state of an ad-hoc session, created if nobody is there yet, with its gate held (the caller releases it).
    /// One that was discarded while we waited for the gate is replaced: in it, agent and viewer would never meet.
    /// </summary>
    private async Task<LiveSession> EnterAdHocSessionAsync(SessionFacts facts, CancellationToken cancellationToken)
    {
        while (true)
        {
            var live = _sessions.GetOrAdd(facts.Id, _ => new LiveSession(facts.Id, facts.Kind, facts.OwnerUserId, facts.Status, _timeProvider.GetSteadyTime()));
            await live.Gate.WaitAsync(cancellationToken).ConfigureAwait(false);
            if (!live.IsDiscarded)
            {
                return live;
            }

            live.Gate.Release();
        }
    }

    /// <summary>Only this very object: another one may have taken its place under the same id meanwhile.</summary>
    private void Remove(LiveSession live) => _sessions.TryRemove(KeyValuePair.Create(live.Id, live));

    /// <summary>Forgets a session in which nobody is and to which nobody may come back; its code stays valid.</summary>
    private void DiscardIfEmptyLocked(LiveSession live)
    {
        if (live.Agent is null && live.Viewers.Count == 0 && live.Status == SessionStatus.WaitingForAgent
            && (live.Departed.Count == 0 || _timeProvider.GetSteadyTime() - live.Departed[^1].LeftAt > ViewerResumePeriod()))
        {
            live.IsDiscarded = true;
            Remove(live);
        }
    }

    // ------------------------------------------------------------------ frames

    /// <summary>Handles one frame from an attached peer.</summary>
    public async Task HandleFrameAsync(PeerConnection from, Frame frame, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(from);
        ArgumentNullException.ThrowIfNull(frame);

        if (!_sessionByPeer.TryGetValue(from.Id, out var live))
        {
            // Idle device: only the heartbeat matters (any frame refreshes it).
            if (frame.BodyCase == Frame.BodyOneofCase.Ping && _deviceByPeer.ContainsKey(from.Id))
            {
                from.Send(new Frame { Pong = new Pong { TimestampMs = frame.Ping.TimestampMs } });
            }

            return;
        }

        switch (frame.BodyCase)
        {
            case Frame.BodyOneofCase.SessionData:
                RouteSessionData(live, from, frame.SessionData);
                break;
            case Frame.BodyOneofCase.KeyExchange:
                RouteKeyExchange(live, from, frame.KeyExchange);
                break;
            case Frame.BodyOneofCase.RecordingData when from.Role == PeerRole.Agent:
                await StoreRecordingAsync(live, from, frame.RecordingData, cancellationToken).ConfigureAwait(false);
                break;
            case Frame.BodyOneofCase.Ping:
                from.Send(new Frame { Pong = new Pong { TimestampMs = frame.Ping.TimestampMs } });
                break;
            case Frame.BodyOneofCase.Pong:
                break; // any message refreshes the heartbeat
            case Frame.BodyOneofCase.ConsentResponse when from.Role == PeerRole.Agent:
                // Not canceled with the connection: a client that says no, or ends the session, often closes right away.
                await HandleConsentResponseAsync(live, frame.ConsentResponse, CancellationToken.None).ConfigureAwait(false);
                break;
            case Frame.BodyOneofCase.TakeControl when from.Role == PeerRole.Viewer:
                await TakeControlAsync(live, from, cancellationToken).ConfigureAwait(false);
                break;
            case Frame.BodyOneofCase.EndSession:
                await EndAsync(
                    live,
                    from.Role == PeerRole.Agent ? SessionEndReasons.EndedByCustomer : SessionEndReasons.EndedBySupporter,
                    from.Role == PeerRole.Agent ? AuditActorType.Guest : AuditActorType.User,
                    from.Role == PeerRole.Agent ? null : ViewerUserId(live, from),
                    CancellationToken.None).ConfigureAwait(false);
                break;
            default:
                LogIgnoredFrame(_logger, frame.BodyCase, from.Role);
                break;
        }
    }

    /// <summary>
    /// A supporter takes mouse and keyboard, also from a colleague: both were allowed to use them by the customer and by
    /// the device's permissions, and both see who has them. Asking the other one first would block the session when that
    /// one is not at the computer.
    /// </summary>
    private async Task TakeControlAsync(LiveSession live, PeerConnection from, CancellationToken cancellationToken)
    {
        await live.Gate.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            if (live.IsEnded || live.ControllerViewerId == from.Id || !live.GrantedViewers.TryGetValue(from.Id, out var viewer)
                || !viewer.Permissions.HasFlag(DevicePermissions.Control))
            {
                return;
            }

            live.ControllerViewerId = from.Id;
            AnnounceParticipantsLocked(live);

            // Not canceled with the connection: it happened, also if the viewer is gone right after it.
            await AuditAsync(live, AuditEventTypes.SessionControlTaken, AuditActorType.User, viewer.UserId.ToString(), from, CancellationToken.None).ConfigureAwait(false);
        }
        finally
        {
            live.Gate.Release();
        }
    }

    /// <summary>Tells every granted viewer who is in the session and who has mouse and keyboard, if that changed.</summary>
    private static void AnnounceParticipantsLocked(LiveSession live)
    {
        var granted = live.Viewers.Values.Where(v => v.Consent == ViewerConsent.Granted).ToList();
        var now = live.ControllerViewerId + "|" + string.Join(',', granted.Select(v => v.Connection.Id));
        if (now == live.AnnouncedParticipants)
        {
            return;
        }

        live.AnnouncedParticipants = now;
        foreach (var receiver in granted)
        {
            receiver.Connection.Send(new Frame
            {
                SessionParticipants = new SessionParticipants
                {
                    SessionId = live.WireId,
                    ControllerViewerId = live.ControllerViewerId ?? string.Empty,
                    Participants =
                    {
                        granted.Select(v => new Participant
                        {
                            ViewerId = v.Connection.Id,
                            DisplayName = v.DisplayName,
                            Permissions = { DeviceService.PermissionNames(v.Permissions) },
                            SameUser = v.UserId == receiver.UserId,
                        }),
                    },
                },
            });
        }
    }

    /// <summary>Called when a peer's connection is gone (closed, aborted or failed).</summary>
    public async Task DetachAsync(PeerConnection peer)
    {
        ArgumentNullException.ThrowIfNull(peer);

        // Only if this connection is still the device's presence: a newer one may replace it at any moment, and the
        // removal (by value) decides – not the look before it.
        if (_deviceByPeer.TryRemove(peer.Id, out var deviceId)
            && _devices.TryGetValue(deviceId, out var device) && ReferenceEquals(device, peer)
            && _devices.TryRemove(new KeyValuePair<Guid, PeerConnection>(deviceId, device)))
        {
            LogDeviceOffline(_logger, deviceId);
            _deviceService.MarkSeen(deviceId);
        }

        if (!_sessionByPeer.TryRemove(peer.Id, out var live))
        {
            return;
        }

        await live.Gate.WaitAsync().ConfigureAwait(false);
        try
        {
            if (live.IsEnded)
            {
                return;
            }

            if (ReferenceEquals(live.Agent, peer))
            {
                live.Agent = null;
                if (peer.IsConfirmed)
                {
                    live.AgentToken?.Confirm();
                }

                foreach (var viewer in live.Viewers.Values.Where(v => v.Consent == ViewerConsent.Requested))
                {
                    viewer.Consent = ViewerConsent.NotAsked; // asked again after a resume
                }

                await SetStatusLockedAsync(live, SessionStatus.Suspended, CancellationToken.None).ConfigureAwait(false);
                await AuditAsync(live, AuditEventTypes.SessionSuspended, AuditActorType.System, null, peer, CancellationToken.None).ConfigureAwait(false);
            }
            else if (live.Viewers.Remove(peer.Id, out var viewer))
            {
                live.AddDeparted(viewer, _timeProvider.GetSteadyTime());
                live.RefreshGrantedViewers();
                live.Agent?.Send(ViewerLeftFrame(live, viewer));
                AnnounceParticipantsLocked(live);
                await AuditAsync(live, AuditEventTypes.SessionViewerLeft, AuditActorType.User, viewer.UserId.ToString(), peer, CancellationToken.None).ConfigureAwait(false);

                if (live.GrantedViewers.IsEmpty && live.Status is SessionStatus.Active or SessionStatus.AwaitingConsent
                    && !live.Viewers.Values.Any(v => v.Consent == ViewerConsent.Requested))
                {
                    await SetStatusLockedAsync(live, SessionStatus.WaitingForViewer, CancellationToken.None).ConfigureAwait(false);
                }
            }

            DiscardIfEmptyLocked(live);
        }
        finally
        {
            live.Gate.Release();
        }
    }

    // ------------------------------------------------------------------ maintenance

    /// <summary>Heartbeats and timeouts. Called every few seconds by <see cref="RelayMaintenance"/>.</summary>
    public async Task TickAsync(CancellationToken cancellationToken)
    {
        await RepeatFailedWorkAsync().ConfigureAwait(false);

        foreach (var live in _sessions.Values)
        {
            try
            {
                await TickSessionAsync(live, cancellationToken).ConfigureAwait(false);
            }
            catch (Exception ex) when (DatabaseErrors.IsDatabaseProblem(ex))
            {
                LogTickFailed(_logger, ex, live.WireId); // the other sessions still get their heartbeats and timeouts
            }
        }
    }

    private async Task TickSessionAsync(LiveSession live, CancellationToken cancellationToken)
    {
        var now = _timeProvider.GetSteadyTime();
        var settings = _options.CurrentValue;

        // Read the session under its gate (viewers are a plain dictionary), act afterwards.
        List<PeerConnection> peers;
        List<string> timedOut;
        string? endReason = null;
        await live.Gate.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            if (live.IsEnded || live.IsDiscarded)
            {
                return;
            }

            DiscardIfEmptyLocked(live);
            peers = live.Peers().ToList();
            timedOut = live.Viewers.Values
                .Where(v => v.Consent == ViewerConsent.Requested && now - v.ConsentRequestedAt >= settings.ConsentTimeout)
                .Select(v => v.Connection.Id)
                .ToList();

            if (live.Status == SessionStatus.Suspended && now - live.StatusSince >= settings.SuspendGracePeriod)
            {
                endReason = SessionEndReasons.ConnectionLost;
            }
            else if (live.Status == SessionStatus.WaitingForViewer && live.Agent is not null
                && now - live.StatusSince >= (live.Kind == SessionKind.Permanent ? settings.DeviceSessionIdleTimeout : settings.ViewerWaitTimeout))
            {
                endReason = SessionEndReasons.NoViewer;
            }
        }
        finally
        {
            live.Gate.Release();
        }

        foreach (var peer in peers)
        {
            Heartbeat(peer, now, live.Id);
        }

        if (endReason is not null)
        {
            await EndAsync(live, endReason, AuditActorType.System, null, cancellationToken).ConfigureAwait(false);
            return;
        }

        foreach (var viewerId in timedOut)
        {
            await RejectViewerAsync(live, viewerId, SessionEndReasons.ConsentTimeout, cancellationToken).ConfigureAwait(false);
        }
    }

    /// <summary>What the database refused before: ends of sessions first, then the checks after an Admin's change.</summary>
    private async Task RepeatFailedWorkAsync()
    {
        await _sessionService.StorePendingEndsAsync().ConfigureAwait(false);

        foreach (var deviceId in _devicesToReevaluate.Keys)
        {
            _devicesToReevaluate.TryRemove(deviceId, out _);
            await ReevaluateDeviceAsync(deviceId).ConfigureAwait(false);
        }

        // Once a minute in any case, like the cookies: "recover-admin" changes a password from outside this process.
        var now = _timeProvider.GetSteadyTime();
        if (_recheckViewers || now - _viewersRechecked >= ViewerCheckInterval)
        {
            _viewersRechecked = now;
            _recheckViewers = false;
            await RecheckViewersAsync().ConfigureAwait(false);
        }
    }

    /// <summary>
    /// At shutdown (a restart or an update): ends every live session as <c>server_restart</c>, telling its agent and
    /// viewers, and closes the idle device connections. Without it the peers only saw the connection drop: viewers tried
    /// to reconnect for minutes, ad-hoc clients tried to resume into a session the next start marks ended, recordings
    /// were not finalized, and the open WebSockets held the shutdown until Docker killed the server.
    /// </summary>
    public async Task ShutdownAsync(CancellationToken cancellationToken)
    {
        // The web server keeps accepting connections until it stops: from here on the relay refuses new peers, and the
        // drain below repeats until nothing that slipped in before the flag is left.
        _stopping = true;
        var ended = new List<LiveSession>();
        while (!_sessions.IsEmpty || !_devices.IsEmpty)
        {
            foreach (var live in _sessions.Values.ToList())
            {
                ended.Add(live);
                try
                {
                    await EndAsync(live, SessionEndReasons.ServerRestart, AuditActorType.System, null, cancellationToken).ConfigureAwait(false);
                }
                catch (Exception ex) when (ex is not OperationCanceledException)
                {
                    LogShutdownEndFailed(_logger, ex, live.Id); // the next start marks it ended
                    Remove(live);
                }
            }

            foreach (var device in _devices.Values)
            {
                device.Complete(); // the agents reconnect once the server is back; detaching removes them
            }

            await Task.Delay(TimeSpan.FromMilliseconds(50), cancellationToken).ConfigureAwait(false); // real time: a short poll
        }

        // The recordings are finalized in the background; the process must not exit before that.
        await Task.WhenAll(ended.Select(live => live.RecordingCompleted)).WaitAsync(cancellationToken).ConfigureAwait(false);
    }

    /// <summary><c>true</c> once <see cref="ShutdownAsync"/> began: no new peers are attached.</summary>
    public bool IsStopping => _stopping;

    /// <summary>While the server stops, new peers are told so and not attached.</summary>
    private bool RefuseWhileStopping(PeerConnection peer)
    {
        if (!_stopping)
        {
            return false;
        }

        peer.Send(ErrorFrame(ErrorCodes.Internal, "the server is stopping"));
        return true;
    }

    /// <summary>
    /// From time to time "last seen" of the devices that are online: if the server crashes or loses power, nobody records
    /// the end of their connections.
    /// </summary>
    public void RecordPresence()
    {
        var now = _timeProvider.GetSteadyTime();
        if (now - _presenceRecorded < PresenceInterval)
        {
            return;
        }

        _presenceRecorded = now;
        foreach (var deviceId in _devices.Keys)
        {
            _deviceService.MarkSeen(deviceId);
        }
    }

    /// <summary>Heartbeat for devices that are online but in no session (those in a session are handled above).</summary>
    public void TickIdleDevices()
    {
        var now = _timeProvider.GetSteadyTime();
        foreach (var device in _devices.Values)
        {
            if (!_sessionByPeer.ContainsKey(device.Id))
            {
                Heartbeat(device, now, null);
            }
        }
    }

    public void Dispose()
    {
        _sessionService.SessionEnded -= OnSessionEndedInDatabase;
        _deviceService.DeviceChanged -= OnDeviceChanged;
        if (_accessChanges is not null)
        {
            _accessChanges.Changed -= OnAccessChanged;
        }
        _deviceSessionGate.Dispose();
    }

    // ------------------------------------------------------------------ internals

    /// <summary>
    /// Binds the agent to the session. <c>sendAuthResult</c> is <c>true</c> for ad-hoc agents (AuthResult with a
    /// fresh resume token); permanent devices got their AuthResult when they came online and re-authenticate with
    /// their key after a connection loss.
    /// </summary>
    private async Task ConnectAgentLockedAsync(LiveSession live, PeerConnection agent, bool resumed, bool sendAuthResult, CancellationToken cancellationToken)
    {
        live.Agent = agent;
        live.AgentKeepsConsent = agent.Capabilities.Contains(PeerCapabilities.ViewerResume);
        _sessionByPeer[agent.Id] = live;
        if (!live.AgentKeepsConsent && live.ConsentPolicy == DeviceConsentPolicy.Ask)
        {
            // Came back while the agent was away, which is now an older version (a device that was rolled back).
            foreach (var viewer in live.Viewers.Values.Where(v => v.ConsentCarriedOver))
            {
                viewer.Consent = ViewerConsent.NotAsked;
            }

            live.RefreshGrantedViewers();
            AnnounceParticipantsLocked(live);
        }

        if (sendAuthResult)
        {
            if (!resumed)
            {
                live.AgentToken = ResumeToken.Create();
            }

            agent.Send(new Frame { AuthResult = new AuthResult { Ok = true, PeerId = agent.Id, ResumeToken = live.AgentToken!.Take() } });
        }

        agent.Send(new Frame
        {
            SessionAssigned = new SessionAssigned
            {
                SessionId = live.WireId,
                ConsentPolicy = (ConsentPolicy)(int)live.ConsentPolicy, // ad-hoc: always Ask; permanent: the device group policy (ADR-0014). Enum values match the wire enum.
                Recording = live.Recording,
                OperatorName = live.OperatorName ?? string.Empty,
                RecordingKey = live.Recording ? _recordingKeys.Current() : null,
            },
        });

        if (!resumed && live.Kind == SessionKind.Permanent)
        {
            await AuditAsync(live, AuditEventTypes.SessionAgentConnected, AuditActorType.Device, live.DeviceId?.ToString(), agent, cancellationToken).ConfigureAwait(false);
        }

        if (resumed)
        {
            await AuditAsync(live, AuditEventTypes.SessionResumed, AuditActorType.Guest, null, agent, cancellationToken).ConfigureAwait(false);
        }

        // Tell the agent who is already there; granted viewers continue, all others are asked.
        foreach (var viewer in live.Viewers.Values)
        {
            agent.Send(ViewerJoinedFrame(live, viewer));
        }

        var target = live.GrantedViewers.IsEmpty ? SessionStatus.WaitingForViewer : SessionStatus.Active;
        if (resumed && target == live.Status)
        {
            // The agent lost its keys with the old connection: viewers must see "Active" again to re-key.
            var state = StateFrame(live);
            foreach (var viewer in live.GrantedViewers.Values)
            {
                viewer.Connection.Send(state);
            }
        }

        await SetStatusLockedAsync(live, target, cancellationToken).ConfigureAwait(false);

        foreach (var viewer in live.Viewers.Values.Where(v => v.Consent == ViewerConsent.NotAsked).ToList())
        {
            await RequestConsentLockedAsync(live, viewer, cancellationToken).ConfigureAwait(false);
        }
    }

    private async Task RequestConsentLockedAsync(LiveSession live, ViewerPeer viewer, CancellationToken cancellationToken)
    {
        if (live.ConsentPolicy != DeviceConsentPolicy.Ask)
        {
            // Notify / silent (permanent devices only): no question; the agent shows the banner for "notify".
            await GrantLockedAsync(live, viewer, live.ConsentPolicy == DeviceConsentPolicy.Notify ? "policy_notify" : "policy_silent", cancellationToken).ConfigureAwait(false);
            return;
        }

        viewer.Consent = ViewerConsent.Requested;
        viewer.ConsentRequestedAt = _timeProvider.GetSteadyTime();

        if (live.Status != SessionStatus.Active)
        {
            await SetStatusLockedAsync(live, SessionStatus.AwaitingConsent, cancellationToken).ConfigureAwait(false);
        }

        live.Agent?.Send(new Frame
        {
            ConsentRequest = new ConsentRequest
            {
                SessionId = live.WireId,
                ViewerId = viewer.Connection.Id,
                SupporterDisplayName = viewer.DisplayName,
                RequestedPermissions = { DeviceService.PermissionNames(viewer.Permissions) },
            },
        });
    }

    private async Task HandleConsentResponseAsync(LiveSession live, ConsentResponse response, CancellationToken cancellationToken)
    {
        if (!response.Granted)
        {
            await RejectViewerAsync(live, response.ViewerId, SessionEndReasons.ConsentDenied, cancellationToken).ConfigureAwait(false);
            return;
        }

        await live.Gate.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            if (live.IsEnded || !live.Viewers.TryGetValue(response.ViewerId ?? string.Empty, out var viewer) || viewer.Consent != ViewerConsent.Requested)
            {
                return;
            }

            await GrantLockedAsync(live, viewer, "granted", cancellationToken).ConfigureAwait(false);
        }
        finally
        {
            live.Gate.Release();
        }
    }

    /// <summary>Lets the viewer onto the data plane (consent given or not required by the policy).</summary>
    private async Task GrantLockedAsync(LiveSession live, ViewerPeer viewer, string auditResult, CancellationToken cancellationToken)
    {
        viewer.Consent = ViewerConsent.Granted;
        if (live.ControllerViewerId is { } controller && viewer.Permissions.HasFlag(DevicePermissions.Control)
            && live.Viewers.TryGetValue(controller, out var controlling) && controlling.UserId == viewer.UserId)
        {
            // The same supporter opened another window (the desktop viewer, a second tab): the newest one is used. The old
            // one kept mouse and keyboard, and the new one showed a picture on which nothing could be clicked.
            live.ControllerViewerId = viewer.Connection.Id;
        }

        live.RefreshGrantedViewers();
        await AuditConsentAsync(live, viewer, auditResult, cancellationToken).ConfigureAwait(false);

        if (live.Status != SessionStatus.Active)
        {
            await SetStatusLockedAsync(live, SessionStatus.Active, cancellationToken).ConfigureAwait(false);
        }
        else
        {
            viewer.Connection.Send(StateFrame(live));
        }

        AnnounceParticipantsLocked(live);

        if (!live.WasStarted)
        {
            live.WasStarted = true;
            await _auditLog.WriteAsync(new AuditEntry(
                AuditEventTypes.SessionStarted, AuditActorType.System, TargetType: "session", TargetId: live.WireId,
                Details: new Dictionary<string, string?> { ["recording"] = live.Recording ? "true" : "false", ["consent_policy"] = live.ConsentPolicy.ToString() }), cancellationToken).ConfigureAwait(false);
        }
    }

    /// <summary>Removes a viewer whose consent was denied or timed out; ends the session if nobody else is there.</summary>
    private async Task RejectViewerAsync(LiveSession live, string? viewerId, string reason, CancellationToken cancellationToken)
    {
        var endSession = false;
        await live.Gate.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            if (live.IsEnded || !live.Viewers.TryGetValue(viewerId ?? string.Empty, out var viewer) || viewer.Consent != ViewerConsent.Requested)
            {
                return;
            }

            live.Viewers.Remove(viewer.Connection.Id);
            _sessionByPeer.TryRemove(viewer.Connection.Id, out _);
            live.RefreshGrantedViewers();

            // The peers first: if the database fails, nobody must be left in a session they are no longer in.
            viewer.Connection.Send(ErrorFrame(ErrorCodes.ConsentDenied, reason));
            viewer.Connection.Complete();
            live.Agent?.Send(ViewerLeftFrame(live, viewer));

            endSession = live.Viewers.Count == 0;
            if (!endSession && live.GrantedViewers.IsEmpty && !live.Viewers.Values.Any(v => v.Consent == ViewerConsent.Requested))
            {
                await SetStatusLockedAsync(live, SessionStatus.WaitingForViewer, cancellationToken).ConfigureAwait(false);
            }

            await AuditConsentAsync(live, viewer, reason == SessionEndReasons.ConsentTimeout ? "timeout" : "denied", cancellationToken).ConfigureAwait(false);
        }
        finally
        {
            live.Gate.Release();
            if (endSession)
            {
                await EndAsync(live, reason, AuditActorType.Guest, null, cancellationToken).ConfigureAwait(false);
            }
        }
    }

    private static void RouteSessionData(LiveSession live, PeerConnection from, SessionData data)
    {
        if (data.SessionId != live.WireId)
        {
            return;
        }

        var droppable = data.Channel == (uint)Channel.Video;
        var required = RequiredPermission(data.Channel);
        if (from.Role == PeerRole.Viewer)
        {
            // Viewers may only talk once the customer agreed, only on channels they have the permission for,
            // and input only from the controlling viewer.
            if (!live.GrantedViewers.TryGetValue(from.Id, out var sender) || !sender.Permissions.HasFlag(required) || live.Agent is not { } agent)
            {
                return;
            }

            data.ViewerId = from.Id; // never trust the sender's claim
            var incoming = new Frame { SessionData = data };
            if (data.Channel == (uint)Channel.Input ? live.SendInput(from.Id, agent, incoming) : agent.Send(incoming, droppable))
            {
                live.AddRelayedBytes(data.Ciphertext.Length);
            }

            return;
        }

        var granted = live.GrantedViewers;
        if (string.IsNullOrEmpty(data.ViewerId))
        {
            var frame = new Frame { SessionData = data };
            foreach (var viewer in granted.Values.Where(v => v.Permissions.HasFlag(required)))
            {
                if (viewer.Connection.Send(frame, droppable))
                {
                    live.AddRelayedBytes(data.Ciphertext.Length);
                }
            }
        }
        else if (granted.TryGetValue(data.ViewerId, out var target) && target.Permissions.HasFlag(required)
            && target.Connection.Send(new Frame { SessionData = data }, droppable))
        {
            live.AddRelayedBytes(data.Ciphertext.Length);
        }
    }

    /// <summary>
    /// Permission a viewer needs to send or receive on a channel. Unknown channels need all permissions, so a newer
    /// agent can never open a side door for restricted viewers.
    /// </summary>
    internal static DevicePermissions RequiredPermission(uint channel) => (DevicePermissions)(int)ChannelPermissions.Required(channel);

    private static void RouteKeyExchange(LiveSession live, PeerConnection from, KeyExchange exchange)
    {
        if (exchange.EphemeralPublicKey.Length is 0 or > 512)
        {
            return;
        }

        exchange.SessionId = live.WireId;
        if (from.Role == PeerRole.Viewer)
        {
            if (live.GrantedViewers.ContainsKey(from.Id))
            {
                exchange.ViewerId = from.Id;
                exchange.DeviceSignature = ByteString.Empty; // only agents sign
                live.Agent?.Send(new Frame { KeyExchange = exchange });
            }

            return;
        }

        if (live.GrantedViewers.TryGetValue(exchange.ViewerId, out var target))
        {
            target.Connection.Send(new Frame { KeyExchange = exchange });
        }
    }

    private async Task EndAsync(LiveSession live, string reason, AuditActorType actorType, string? actorId, CancellationToken cancellationToken)
    {
        await live.Gate.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            if (live.IsEnded)
            {
                return;
            }

            // Persist first (raises SessionEnded; its handler waits for the gate and then finds the session closed),
            // then tell the peers – whatever happens: "ended" must never leave a supporter connected. Not canceled
            // either: the caller's connection may close at this very moment.
            live.Status = SessionStatus.Ended;
            if (await _sessionService.EndReliablyAsync(live.Id, reason, live.BytesRelayed, actorType, actorId).ConfigureAwait(false) is { } problem)
            {
                LogEndNotStored(_logger, problem, live.WireId);
            }

            CloseLocked(live, reason);
        }
        finally
        {
            live.Gate.Release();
        }
    }

    /// <summary>
    /// Stores a chunk of the agent's recording (ADR-0031). Never forwarded. Chunks of sessions that are not recorded, of
    /// another session or out of order are dropped and logged – a misbehaving agent does not end the session.
    /// </summary>
    private async Task StoreRecordingAsync(LiveSession live, PeerConnection from, RecordingData data, CancellationToken cancellationToken)
    {
        if (live.RecordingFailed && ReferenceEquals(live.Agent, from))
        {
            return; // the recording ended with a storage error: the agent's further chunks are expected, not misbehavior
        }

        RecordingAppendResult result;
        try
        {
            result = live.Recording && ReferenceEquals(live.Agent, from) && data.SessionId == live.WireId
                ? await _recordings.AppendAsync(live.Id, data, cancellationToken).ConfigureAwait(false)
                : RecordingAppendResult.Rejected;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or Microsoft.EntityFrameworkCore.DbUpdateException or System.Data.Common.DbException)
        {
            // Disk full, folder not writable, database unavailable: the session goes on (the recording ends here,
            // as at the size limit) – an exception here would disconnect the agent, and it would fail again after
            // every reconnect.
            if (live.FirstRecordingFailure())
            {
                LogRecordingStoreFailed(_logger, ex, live.WireId);
            }

            return;
        }

        if (result == RecordingAppendResult.Rejected)
        {
            // Once per session as a warning: a misbehaving agent must not flood the log (security review F7).
            if (live.FirstRecordingRejection())
            {
                LogRecordingChunkRejected(_logger, live.WireId);
            }
            else
            {
                LogRecordingChunkRejectedAgain(_logger, live.WireId);
            }
        }
    }

    private async Task CompleteRecordingAsync(LiveSession live)
    {
        try
        {
            await _recordings.EndSessionAsync(live.Id).ConfigureAwait(false);
        }
        catch (Exception ex) when (ex is IOException or Microsoft.EntityFrameworkCore.DbUpdateException or InvalidOperationException)
        {
            LogRecordingCompleteFailed(_logger, ex, live.WireId);
        }
    }

    private void CloseLocked(LiveSession live, string reason)
    {
        live.RecordingCompleted = CompleteRecordingAsync(live); // under the session lock: the file is closed in the background
        live.Status = SessionStatus.Ended;
        var ended = new Frame { SessionState = new SessionState { SessionId = live.WireId, Status = WireStatus.Ended, EndReason = reason } };
        foreach (var peer in live.Peers().ToList())
        {
            peer.Send(ended);
            _sessionByPeer.TryRemove(peer.Id, out _);
            if (!_deviceByPeer.ContainsKey(peer.Id))
            {
                peer.Complete(); // permanent devices stay connected (idle presence)
            }
        }

        live.Agent = null;
        live.Viewers.Clear();
        live.Departed.Clear();
        live.RefreshGrantedViewers();
        Remove(live);
    }

    /// <summary>A supporter, an Admin or the maintenance job ended the session in the database: close the connections.</summary>
    private void OnSessionEndedInDatabase(object? sender, SessionEndedEventArgs e)
    {
        if (_sessions.TryGetValue(e.SessionId, out var live))
        {
            _ = CloseFromDatabaseAsync(live, e.Reason);
        }
    }

    private async Task CloseFromDatabaseAsync(LiveSession live, string reason)
    {
        try
        {
            await live.Gate.WaitAsync().ConfigureAwait(false);
            try
            {
                if (!live.IsEnded)
                {
                    CloseLocked(live, reason);
                }
            }
            finally
            {
                live.Gate.Release();
            }
        }
        catch (ObjectDisposedException)
        {
            // shutting down
        }
    }

    /// <summary>An Admin disabled, removed or moved a device: end its session and, unless it is still active, disconnect it.</summary>
    private void OnDeviceChanged(object? sender, DeviceChangedEventArgs e) => _ = ReevaluateDeviceAsync(e.DeviceId);

    /// <summary>Applies what the database says about a connected device now.</summary>
    internal async Task ReevaluateDeviceAsync(Guid deviceId)
    {
        try
        {
            var facts = await _deviceService.GetFactsAsync(deviceId).ConfigureAwait(false);
            if (facts is { Status: DeviceStatus.Active })
            {
                // Moved to another group: the supporters in its session keep only what the new group grants them.
                await RecheckViewersAsync().ConfigureAwait(false);
                return;
            }

            if (FindDeviceSession(deviceId) is { } live)
            {
                await EndAsync(live, SessionEndReasons.DeviceDisabled, AuditActorType.System, null, CancellationToken.None).ConfigureAwait(false);
            }

            if (_devices.TryGetValue(deviceId, out var device))
            {
                device.Send(ErrorFrame(ErrorCodes.NotAuthorized, "device disabled or removed"));
                device.Complete();
            }
        }
        catch (Exception ex) when (ex is ObjectDisposedException or OperationCanceledException)
        {
            // shutting down
        }
        catch (Exception ex) when (DatabaseErrors.IsDatabaseProblem(ex))
        {
            LogRecheckFailed(_logger, ex);
            _devicesToReevaluate[deviceId] = 0; // the device must not stay connected: again with the next tick
        }
    }

    /// <summary>An Admin disabled a user, took the Admin role or changed a group permission, or a login ended (<see cref="AccessChanges"/>).</summary>
    private void OnAccessChanged(object? sender, EventArgs e) => _ = RecheckViewersAsync();

    /// <summary>
    /// Checks every connected supporter's permissions again and removes those who lost any of what they joined with
    /// (disabled, no longer Admin, group permission reduced), and those whose login ended (logged out, password or second
    /// factor changed – often because someone else got hold of it). They may join again with what is left. A viewer's
    /// permissions are otherwise fixed when it joins, so without this a disabled supporter stayed in the session.
    /// </summary>
    internal async Task RecheckViewersAsync()
    {
        try
        {
            foreach (var live in _sessions.Values.Where(s => !s.IsEnded).ToList())
            {
                List<ViewerPeer> viewers;
                await live.Gate.WaitAsync().ConfigureAwait(false);
                try
                {
                    viewers = [.. live.Viewers.Values];
                }
                finally
                {
                    live.Gate.Release();
                }

                foreach (var viewer in viewers)
                {
                    if (await RefusalAsync(live.Id, viewer.UserId, viewer.Permissions, viewer.Login, CancellationToken.None).ConfigureAwait(false) is { } refusal)
                    {
                        await RevokeViewerAsync(live, viewer, refusal).ConfigureAwait(false);
                    }
                }
            }
        }
        catch (Exception ex) when (ex is ObjectDisposedException or OperationCanceledException)
        {
            // shutting down
        }
        catch (Exception ex) when (DatabaseErrors.IsDatabaseProblem(ex))
        {
            LogRecheckFailed(_logger, ex);
            _recheckViewers = true; // withdrawn access must not stay: again with the next tick
        }
    }

    /// <summary>
    /// Why a supporter may not (or no longer) take part, as an error code: a needed permission is missing, or the login they
    /// came with ended. <c>null</c> if they may.
    /// </summary>
    private async Task<string?> RefusalAsync(
        Guid sessionId, Guid userId, DevicePermissions needed, LoginReference? login, CancellationToken cancellationToken)
    {
        var current = await _sessionService.GetViewerPermissionsAsync(sessionId, userId, cancellationToken).ConfigureAwait(false);
        if ((current & needed) != needed)
        {
            return ErrorCodes.AccessRevoked;
        }

        return !_revokedLogins.IsRevoked(login?.LoginId)
            && await _sessionService.IsLoginCurrentAsync(userId, login, cancellationToken).ConfigureAwait(false)
                ? null
                : ErrorCodes.LoginEnded;
    }

    private static string RefusalText(string refusal) => refusal == ErrorCodes.LoginEnded ? "login ended" : "access withdrawn";

    /// <summary>
    /// Removes a supporter whose access was withdrawn or whose login ended; the session goes on (waits for a viewer if it was
    /// the last).
    /// </summary>
    private async Task RevokeViewerAsync(LiveSession live, ViewerPeer viewer, string refusal)
    {
        await live.Gate.WaitAsync().ConfigureAwait(false);
        try
        {
            if (live.IsEnded || !live.Viewers.TryGetValue(viewer.Connection.Id, out var current) || !ReferenceEquals(current, viewer))
            {
                return;
            }

            // Out of the session first, so nothing it still sends is relayed; then tell it and close the connection.
            live.Viewers.Remove(viewer.Connection.Id);
            _sessionByPeer.TryRemove(viewer.Connection.Id, out _);
            live.RefreshGrantedViewers();
            viewer.Connection.Send(ErrorFrame(refusal, RefusalText(refusal)));
            viewer.Connection.Complete();
            live.Agent?.Send(ViewerLeftFrame(live, viewer));
            AnnounceParticipantsLocked(live);
            if (live.GrantedViewers.IsEmpty && live.Status is SessionStatus.Active or SessionStatus.AwaitingConsent
                && !live.Viewers.Values.Any(v => v.Consent == ViewerConsent.Requested))
            {
                await SetStatusLockedAsync(live, SessionStatus.WaitingForViewer, CancellationToken.None).ConfigureAwait(false);
            }

            await _auditLog.WriteAsync(new AuditEntry(
                AuditEventTypes.SessionViewerLeft, AuditActorType.System, Ip: viewer.Connection.RemoteAddress?.ToString(),
                TargetType: "session", TargetId: live.WireId,
                Details: new Dictionary<string, string?> { ["user"] = viewer.UserId.ToString(), ["reason"] = refusal == ErrorCodes.LoginEnded ? "login_ended" : "access_revoked" }),
                CancellationToken.None).ConfigureAwait(false);
        }
        finally
        {
            live.Gate.Release();
        }
    }

    private LiveSession? FindDeviceSession(Guid deviceId) =>
        _sessions.Values.FirstOrDefault(s => s.DeviceId == deviceId && !s.IsEnded);

    private void Heartbeat(PeerConnection peer, DateTimeOffset now, Guid? sessionId)
    {
        if (now - peer.LastReceived > HeartbeatTimeout)
        {
            LogHeartbeatTimeout(_logger, peer.Role, sessionId);
            peer.Abort();
        }
        else if (now - peer.LastPingSent >= HeartbeatInterval)
        {
            peer.LastPingSent = now;
            peer.Send(new Frame { Ping = new Ping { TimestampMs = (ulong)_timeProvider.GetUtcNow().ToUnixTimeMilliseconds() } });
        }
    }

    private static Frame ViewerLeftFrame(LiveSession live, ViewerPeer viewer) =>
        new() { ViewerLeft = new ViewerLeft { SessionId = live.WireId, ViewerId = viewer.Connection.Id } };

    private static Frame ViewerJoinedFrame(LiveSession live, ViewerPeer viewer) => new()
    {
        ViewerJoined = new ViewerJoined
        {
            SessionId = live.WireId,
            ViewerId = viewer.Connection.Id,
            DisplayName = viewer.DisplayName,
            Permissions = { DeviceService.PermissionNames(viewer.Permissions) },
            PreviousViewerIds = { viewer.PreviousIds },
        },
    };

    private async Task SetStatusLockedAsync(LiveSession live, SessionStatus status, CancellationToken cancellationToken)
    {
        if (live.Status == status)
        {
            return;
        }

        live.Status = status;
        live.StatusSince = _timeProvider.GetSteadyTime();

        // Persist first, then notify: whoever reacts to the notification sees the stored state. If that fails, the peers
        // are told all the same – the stored state only feeds the session list, and the next change corrects it.
        try
        {
            await _sessionService.UpdateStatusAsync(live.Id, status, cancellationToken).ConfigureAwait(false);
        }
        catch (Exception ex) when (DatabaseErrors.IsDatabaseProblem(ex))
        {
            LogStatusNotStored(_logger, ex, live.WireId, status);
        }

        live.Agent?.Send(StateFrame(live));
        foreach (var viewer in live.Viewers.Values)
        {
            viewer.Connection.Send(StateFrame(live, viewer));
        }
    }

    private Task AuditAsync(LiveSession live, string eventType, AuditActorType actorType, string? actorId, PeerConnection peer, CancellationToken cancellationToken) =>
        _auditLog.WriteAsync(new AuditEntry(
            eventType, actorType, ActorId: actorId, Ip: peer.RemoteAddress?.ToString(),
            TargetType: "session", TargetId: live.WireId), cancellationToken);

    private Task AuditConsentAsync(LiveSession live, ViewerPeer viewer, string result, CancellationToken cancellationToken) =>
        _auditLog.WriteAsync(new AuditEntry(
            AuditEventTypes.SessionConsent, AuditActorType.Guest, Ip: live.Agent?.RemoteAddress?.ToString(),
            TargetType: "session", TargetId: live.WireId,
            Details: new Dictionary<string, string?> { ["result"] = result, ["supporter"] = viewer.UserId.ToString() }), cancellationToken);

    /// <summary>Uses the immutable snapshot – safe without holding the gate.</summary>
    private static string? ViewerUserId(LiveSession live, PeerConnection peer) =>
        live.GrantedViewers.TryGetValue(peer.Id, out var viewer) ? viewer.UserId.ToString() : null;

    private static Frame StateFrame(LiveSession live) =>
        new() { SessionState = new SessionState { SessionId = live.WireId, Status = (WireStatus)(int)live.Status } };

    /// <summary>
    /// The state as <paramref name="viewer"/> sees it: in a running session, one the customer has not allowed yet waits
    /// for the answer. "Active" told it "connected", and nothing happened.
    /// </summary>
    private static Frame StateFrame(LiveSession live, ViewerPeer viewer)
    {
        var frame = StateFrame(live);
        if (live.Status == SessionStatus.Active && viewer.Consent != ViewerConsent.Granted)
        {
            frame.SessionState.Status = WireStatus.AwaitingConsent;
        }

        return frame;
    }

    internal static Frame ErrorFrame(string code, string detail) => new() { Error = new Error { Code = code, Detail = detail } };

    [LoggerMessage(Level = LogLevel.Error, Message = "The end of session {SessionId} could not be stored; its connections are closed, storing is repeated")]
    private static partial void LogEndNotStored(ILogger logger, Exception exception, string sessionId);

    [LoggerMessage(Level = LogLevel.Error, Message = "Session {SessionId} is {Status}, but that could not be stored")]
    private static partial void LogStatusNotStored(ILogger logger, Exception exception, string sessionId, SessionStatus status);

    [LoggerMessage(Level = LogLevel.Error, Message = "Maintenance of session {SessionId} failed; repeated with the next tick")]
    private static partial void LogTickFailed(ILogger logger, Exception exception, string sessionId);

    [LoggerMessage(Level = LogLevel.Warning, Message = "Session {SessionId} could not be ended at shutdown; the next start marks it ended")]
    private static partial void LogShutdownEndFailed(ILogger logger, Exception exception, Guid sessionId);

    [LoggerMessage(Level = LogLevel.Error, Message = "The recording of session {SessionId} could not be finalized (size and end are missing)")]
    private static partial void LogRecordingCompleteFailed(ILogger logger, Exception exception, string sessionId);

    [LoggerMessage(Level = LogLevel.Error, Message = "The recording of session {SessionId} could not be stored; it ends here, the session goes on")]
    private static partial void LogRecordingStoreFailed(ILogger logger, Exception exception, string sessionId);

    [LoggerMessage(Level = LogLevel.Warning, Message = "Recording chunk of session {SessionId} rejected (not recorded, wrong session or out of order)")]
    private static partial void LogRecordingChunkRejected(ILogger logger, string sessionId);

    [LoggerMessage(Level = LogLevel.Debug, Message = "Another recording chunk of session {SessionId} rejected")]
    private static partial void LogRecordingChunkRejectedAgain(ILogger logger, string sessionId);

    [LoggerMessage(Level = LogLevel.Warning, Message = "Device {DeviceId} connected again from {Address}; its connection from {PreviousAddress} was closed. If this repeats, two machines share the device's identity (cloned?) – remove one and enroll it anew")]
    private static partial void LogDeviceSuperseded(ILogger logger, Guid deviceId, string? address, string? previousAddress);

    [LoggerMessage(Level = LogLevel.Error, Message = "Devices or supporters in live sessions could not be checked again after an access change; repeated with the next tick")]
    private static partial void LogRecheckFailed(ILogger logger, Exception exception);

    [LoggerMessage(Level = LogLevel.Debug, Message = "Ignored {Frame} frame from {Role}")]
    private static partial void LogIgnoredFrame(ILogger logger, Frame.BodyOneofCase frame, PeerRole role);

    [LoggerMessage(Level = LogLevel.Information, Message = "{Role} of session {SessionId} timed out (no heartbeat)")]
    private static partial void LogHeartbeatTimeout(ILogger logger, PeerRole role, Guid? sessionId);

    [LoggerMessage(Level = LogLevel.Information, Message = "Device {DeviceId} is online")]
    private static partial void LogDeviceOnline(ILogger logger, Guid deviceId);

    [LoggerMessage(Level = LogLevel.Information, Message = "Device {DeviceId} went offline")]
    private static partial void LogDeviceOffline(ILogger logger, Guid deviceId);
}
