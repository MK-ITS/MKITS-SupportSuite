// SPDX-License-Identifier: AGPL-3.0-only
// Copyright (C) MK-ITSolutions and contributors

using System.Collections.Immutable;
using MKITS.SupportSuite.Common.Protocol.V0;
using MKITS.SupportSuite.Server.Features.Devices;
using MKITS.SupportSuite.Server.Features.Identity;
using MKITS.SupportSuite.Server.Features.Sessions;
using SessionStatus = MKITS.SupportSuite.Server.Features.Sessions.SessionStatus;

namespace MKITS.SupportSuite.Server.Features.Relay;

/// <summary>Consent state of one viewer.</summary>
public enum ViewerConsent
{
    /// <summary>The agent is not connected yet; the request is sent when it is.</summary>
    NotAsked,

    /// <summary><c>ConsentRequest</c> sent, waiting for the customer.</summary>
    Requested,

    /// <summary>The viewer may exchange keys and session data.</summary>
    Granted,
}

/// <summary>A connected supporter with what it may do in this session (from the viewer ticket).</summary>
public sealed class ViewerPeer(PeerConnection connection, Guid userId, string displayName, DevicePermissions permissions)
{
    public PeerConnection Connection { get; } = connection;

    public Guid UserId { get; } = userId;

    public string DisplayName { get; } = displayName;

    public DevicePermissions Permissions { get; } = permissions;

    /// <summary>The login this supporter came with; the connection ends with it.</summary>
    public LoginReference? Login { get; init; }

    public ViewerConsent Consent { get; set; } = ViewerConsent.NotAsked;

    public DateTimeOffset ConsentRequestedAt { get; set; }

    /// <summary>The consent was given to an earlier connection; worth nothing to an agent that does not keep it.</summary>
    public bool ConsentCarriedOver { get; init; }

    /// <summary>Lets this supporter come back after a lost connection.</summary>
    public ResumeToken Token { get; init; } = ResumeToken.Create();

    /// <summary>The ids of this supporter's lost connections, newest last (the agent knows the consent by one of them).</summary>
    public IReadOnlyList<string> PreviousIds { get; init; } = [];
}

/// <summary>A supporter whose connection ended; may come back for a while without being asked about again.</summary>
/// <param name="Viewer">The supporter.</param>
/// <param name="LeftAt">When the connection ended.</param>
/// <param name="HadControl">Gets mouse and keyboard back, also from a colleague who had them in the meantime.</param>
public sealed record DepartedViewer(ViewerPeer Viewer, DateTimeOffset LeftAt, bool HadControl);

/// <summary>
/// In-memory state of a session with at least one connected peer. All changes happen while holding
/// <see cref="Gate"/>; the data plane only reads the immutable snapshots <see cref="Agent"/> and
/// <see cref="GrantedViewers"/> so that video never waits for a state change.
/// </summary>
public sealed class LiveSession(Guid id, SessionKind kind, Guid ownerUserId, SessionStatus status, DateTimeOffset now)
{
    /// <summary>
    /// Far longer than a viewer tries to come back: one that is too late is recognized, and not taken for somebody who
    /// guesses tokens (IP bans).
    /// </summary>
    private static readonly TimeSpan DepartedRetention = TimeSpan.FromMinutes(15);

    private long _bytesRelayed;
    private volatile PeerConnection? _agent;
    private readonly Lock _inputOrder = new();
    private volatile string? _controllerViewerId;
    private volatile ImmutableDictionary<string, ViewerPeer> _grantedViewers = ImmutableDictionary<string, ViewerPeer>.Empty;

    public Guid Id { get; } = id;

    public string WireId { get; } = id.ToString();

    public SessionKind Kind { get; } = kind;

    /// <summary>The permanent device of this session (<c>null</c> for ad-hoc sessions).</summary>
    public Guid? DeviceId { get; init; }

    /// <summary>Ad-hoc sessions always ask (ADR-0014); permanent ones follow the device group.</summary>
    public DeviceConsentPolicy ConsentPolicy { get; init; } = DeviceConsentPolicy.Ask;

    /// <summary>The session is recorded by its agent (ADR-0031); fixed when the session goes live.</summary>
    public bool Recording { get; set; }

    private int _recordingRejectionLogged;
    private int _recordingFailureLogged;

    /// <summary>
    /// <c>true</c> the first time only: the first rejected recording chunk is logged as a warning, later ones at debug
    /// level. Thread-safe without <c>Gate</c> – the agent's and the viewers' frames are handled concurrently.
    /// </summary>
    public bool FirstRecordingRejection() => Interlocked.Exchange(ref _recordingRejectionLogged, 1) == 0;

    /// <summary><c>true</c> the first time storing this session's recording failed (logged as an error once).</summary>
    public bool FirstRecordingFailure() => Interlocked.Exchange(ref _recordingFailureLogged, 1) == 0;

    /// <summary>Storing this session's recording failed: further chunks are dropped without further work.</summary>
    public bool RecordingFailed => Volatile.Read(ref _recordingFailureLogged) != 0;

    public Guid OwnerUserId { get; } = ownerUserId;

    public SemaphoreSlim Gate { get; } = new(1, 1);

    public SessionStatus Status { get; set; } = status;

    /// <summary>When <see cref="Status"/> last changed (drives the timeouts).</summary>
    public DateTimeOffset StatusSince { get; set; } = now;

    public bool IsEnded => Status == SessionStatus.Ended;

    /// <summary>Finalizing the recording after the end (runs in the background; awaited at shutdown).</summary>
    public Task RecordingCompleted { get; set; } = Task.CompletedTask;

    public PeerConnection? Agent
    {
        get => _agent;
        set => _agent = value;
    }

    public string? OperatorName { get; set; }

    /// <summary>Lets an ad-hoc agent come back after a lost connection.</summary>
    public ResumeToken? AgentToken { get; set; }

    /// <summary>The agent keeps the customer's consent for a viewer that comes back (<c>viewer.resume</c>).</summary>
    public bool AgentKeepsConsent { get; set; }

    /// <summary>Supporters whose connection ended, oldest first. Only touched under <see cref="Gate"/>.</summary>
    public List<DepartedViewer> Departed { get; } = [];

    /// <summary>Taken out of the hub because nobody was there: whoever waited for <see cref="Gate"/> needs a new one.</summary>
    public bool IsDiscarded { get; set; }

    /// <summary>All viewers (any consent state), keyed by viewer id. Only touched under <see cref="Gate"/>.</summary>
    public Dictionary<string, ViewerPeer> Viewers { get; } = new(StringComparer.Ordinal);

    /// <summary>Snapshot of viewers allowed on the data plane.</summary>
    public ImmutableDictionary<string, ViewerPeer> GrantedViewers => _grantedViewers;

    /// <summary>
    /// Viewer allowed to send input: the first granted one with the Control permission, until another one takes it
    /// (<c>TakeControl</c>) or it leaves. Changed under <see cref="Gate"/>, read by the data plane
    /// (<see cref="SendInput"/>).
    /// </summary>
    public string? ControllerViewerId
    {
        get => _controllerViewerId;
        set
        {
            lock (_inputOrder)
            {
                _controllerViewerId = value;
            }
        }
    }

    /// <summary>
    /// Passes input to the agent if <paramref name="viewerId"/> has the control, as one step: once somebody else has it,
    /// nothing of the one before can follow, which the agent would take for another change.
    /// </summary>
    public bool SendInput(string viewerId, PeerConnection agent, Frame frame)
    {
        lock (_inputOrder)
        {
            return _controllerViewerId == viewerId && agent.Send(frame); // only queued, does not block
        }
    }

    /// <summary>What the viewers were told last about who is there and who has control.</summary>
    public string AnnouncedParticipants { get; set; } = string.Empty;

    /// <summary><c>true</c> once the session was Active at least once (audit <c>session.started</c> only once).</summary>
    public bool WasStarted { get; set; }

    public long BytesRelayed => Interlocked.Read(ref _bytesRelayed);

    public void AddRelayedBytes(int count) => Interlocked.Add(ref _bytesRelayed, count);

    /// <summary>Rebuilds <see cref="GrantedViewers"/> after a change of <see cref="Viewers"/>. Call under <see cref="Gate"/>.</summary>
    public void RefreshGrantedViewers()
    {
        _grantedViewers = Viewers.Where(v => v.Value.Consent == ViewerConsent.Granted).ToImmutableDictionary(StringComparer.Ordinal);
        if (ControllerViewerId is not null && !_grantedViewers.ContainsKey(ControllerViewerId))
        {
            ControllerViewerId = null;
        }

        ControllerViewerId ??= _grantedViewers.Values
            .Where(v => v.Permissions.HasFlag(DevicePermissions.Control))
            .Select(v => v.Connection.Id)
            .FirstOrDefault();
    }

    /// <summary>
    /// Remembers a supporter whose connection ended. Before <see cref="RefreshGrantedViewers"/>, which
    /// passes the control on.
    /// </summary>
    public void AddDeparted(ViewerPeer viewer, DateTimeOffset now)
    {
        Departed.RemoveAll(d => now - d.LeftAt > DepartedRetention);
        Departed.Add(new DepartedViewer(viewer, now, ControllerViewerId == viewer.Connection.Id));
    }

    /// <summary>All connected peers.</summary>
    public IEnumerable<PeerConnection> Peers()
    {
        if (_agent is { } agent)
        {
            yield return agent;
        }

        foreach (var viewer in Viewers.Values)
        {
            yield return viewer.Connection;
        }
    }
}
