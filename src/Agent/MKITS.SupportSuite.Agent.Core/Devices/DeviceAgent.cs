// SPDX-License-Identifier: AGPL-3.0-only
// Copyright (C) MK-ITSolutions and contributors

using Google.Protobuf;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using MKITS.SupportSuite.Agent.Core.Features;
using MKITS.SupportSuite.Agent.Core.Logging;
using MKITS.SupportSuite.Agent.Core.Recording;
using MKITS.SupportSuite.Agent.Core.Sessions;
using MKITS.SupportSuite.Agent.Core.Updates;
using MKITS.SupportSuite.Common;
using MKITS.SupportSuite.Common.Protocol;
using MKITS.SupportSuite.Common.Protocol.V0;
using MKITS.SupportSuite.Common.Transport;

namespace MKITS.SupportSuite.Agent.Core.Devices;

/// <summary>Why <see cref="DeviceAgent.RunAsync"/> returned (it normally runs until cancelled).</summary>
public enum DeviceAgentStopReason
{
    Cancelled,

    /// <summary>Not enrolled and no enrollment token configured.</summary>
    NotEnrolled,

    /// <summary>The enrollment token was rejected (invalid, expired, revoked or used up).</summary>
    EnrollmentRejected,
}

/// <summary>
/// The installed agent (docs/protocol.md §3, "Permanent devices"): enrolls once, then keeps a connection to the
/// server authenticated with the device key, waits idle, and serves the sessions supporters open over that
/// connection. Reconnects with backoff whenever the connection is lost; a session interrupted by a short loss
/// continues (the server binds the device again).
/// </summary>
public sealed class DeviceAgent : IAsyncDisposable
{
    private readonly DeviceAgentOptions _options;
    private readonly IWebSocketConnector _connector;
    private readonly IDeviceIdentityStore _store;
    private readonly IAgentUserInterface _ui;
    private readonly IReadOnlyList<ISessionChannelHandler> _handlers;
    private readonly TimeProvider _timeProvider;
    private readonly ILogger _log;
    private bool _reportedHealthy;
    private SessionEngine? _engine;
    private DeviceIdentity? _identity;
    private volatile FrameSocket? _socket;

    /// <summary>The session the user ended, until the server confirmed it.</summary>
    private volatile EndRequest? _endRequest;

    /// <summary>The session that was running when the connection was lost; the server may resume it.</summary>
    private volatile string? _interruptedSessionId;

    /// <summary>The server resumed the session of <see cref="_endRequest"/> on this connection: its frames are ignored.</summary>
    private bool _refusing;
    private readonly Lock _retryGate = new();
    private CancellationTokenSource? _retryWait;

    public DeviceAgent(
        DeviceAgentOptions options,
        IWebSocketConnector connector,
        IDeviceIdentityStore store,
        IAgentUserInterface ui,
        IEnumerable<ISessionChannelHandler> handlers,
        TimeProvider? timeProvider = null)
    {
        ArgumentNullException.ThrowIfNull(options);
        ArgumentNullException.ThrowIfNull(connector);
        ArgumentNullException.ThrowIfNull(store);
        ArgumentNullException.ThrowIfNull(ui);
        ArgumentNullException.ThrowIfNull(handlers);

        _options = options;
        _connector = connector;
        _store = store;
        _ui = ui;
        _handlers = handlers.ToList();
        _timeProvider = timeProvider ?? TimeProvider.System;
        _log = (ILogger?)options.LoggerFactory?.CreateLogger<DeviceAgent>() ?? NullLogger.Instance;
    }

    /// <summary>The enrolled device id (after enrollment or loading the identity).</summary>
    public Guid? DeviceId => _identity?.DeviceId;

    /// <summary>The current session, if any.</summary>
    public string? SessionId => _engine?.SessionId;

    /// <summary>Runs until cancelled, or returns early when the device cannot be enrolled.</summary>
    public async Task<DeviceAgentStopReason> RunAsync(CancellationToken cancellationToken)
    {
        try
        {
            _identity ??= _store.Load();
            if (_identity is null)
            {
                if (string.IsNullOrWhiteSpace(_options.EnrollmentToken))
                {
                    return DeviceAgentStopReason.NotEnrolled;
                }

                _identity = await EnrollWithRetryAsync(cancellationToken).ConfigureAwait(false);
                if (_identity is null)
                {
                    return DeviceAgentStopReason.EnrollmentRejected;
                }
            }

            _engine?.EndSession();
            _engine?.Dispose();
            _engine = new SessionEngine(
                _ui, _handlers, _options.ServerUri.Host, _identity.Sign, _options.LoggerFactory?.CreateLogger<SessionEngine>(),
                recordingStills: RecordingStills.From(_handlers), timeProvider: _timeProvider);
            var delay = _options.MinReconnectDelay;
            while (!cancellationToken.IsCancellationRequested)
            {
                _ui.OnStatusChanged(AgentStatus.Connecting, _options.ServerUri.Host);
                var outcome = await ConnectAsync(cancellationToken).ConfigureAwait(false);
                switch (outcome)
                {
                    case null:
                        delay = _options.MinReconnectDelay;
                        var closedWith = await ServeAsync(cancellationToken).ConfigureAwait(false);

                        // Keys are bound to the connection. If the session survives (short loss), the server sends
                        // SessionAssigned again after the reconnect and announces the viewers again.
                        _interruptedSessionId = _engine.SessionId ?? _interruptedSessionId;
                        _engine.EndSession();
                        if (closedWith == ErrorCodes.Superseded)
                        {
                            // Another connection with this identity took over – after a network change that was us, and
                            // waiting costs nothing; on a cloned machine, reconnecting at once would push the twin out
                            // every second.
                            _log.Superseded(_options.RejectedRetryInterval); // the UI heard "Ended" with the error already
                            await Task.Delay(RetryDelay.Jitter(_options.RejectedRetryInterval), _timeProvider, cancellationToken).ConfigureAwait(false);
                            continue;
                        }

                        _ui.OnStatusChanged(AgentStatus.Reconnecting, null);
                        _log.Reconnecting(delay);
                        break;
                    case ErrorCodes.NotAuthorized:
                        _log.ServerRefused(outcome); // waiting for approval, or disabled
                        _ui.OnStatusChanged(AgentStatus.PendingApproval, null);
                        await Task.Delay(RetryDelay.Jitter(_options.ApprovalPollInterval), _timeProvider, cancellationToken).ConfigureAwait(false);
                        continue;
                    case ErrorCodes.AuthFailed:
                        _log.ServerRefused(outcome);
                        _ui.OnStatusChanged(AgentStatus.Ended, outcome);
                        await Task.Delay(RetryDelay.Jitter(_options.RejectedRetryInterval), _timeProvider, cancellationToken).ConfigureAwait(false);
                        continue;
                    default:
                        _ui.OnStatusChanged(AgentStatus.Reconnecting, outcome);
                        _log.Reconnecting(delay);
                        break;
                }

                await WaitBeforeRetryAsync(delay, cancellationToken).ConfigureAwait(false);
                delay = TimeSpan.FromTicks(Math.Min(delay.Ticks * 2, _options.MaxReconnectDelay.Ticks));
            }
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            // stopping
        }

        return DeviceAgentStopReason.Cancelled;
    }

    /// <summary>The end user ended the current session (the "End session" button is always available).</summary>
    /// <remarks>
    /// A server resumes the session of a device that lost its connection, so sending the wish once is not enough: on a dead
    /// connection it gets lost, and the supporter would be back after the reconnect. It is remembered until the server
    /// confirmed the end, and the session is refused if it is resumed before. Without a confirmation within
    /// <see cref="AgentSession.EndTimeout"/>, this connection is dropped – and the supporter with it.
    /// </remarks>
    public async Task EndSessionAsync()
    {
        // Also while reconnecting: the user may click just when the loss is noticed and the window is about to close.
        if ((_engine?.SessionId ?? _interruptedSessionId) is not { } sessionId)
        {
            return;
        }

        // The order matters: remembered first, so a reconnect from here on refuses the session; then the connection is read,
        // so one that was made before is told.
        if (_endRequest is not { } request || request.SessionId != sessionId)
        {
            _endRequest = request = new EndRequest(sessionId);
        }

        if (_socket is not { } socket)
        {
            return;
        }

        using var limit = new CancellationTokenSource(AgentSession.EndTimeout, _timeProvider);
        try
        {
            await socket.SendAsync(EndFrame(sessionId), limit.Token).ConfigureAwait(false);
            await request.Confirmed.Task.WaitAsync(limit.Token).ConfigureAwait(false);
        }
        catch (Exception ex) when (ex is System.Net.WebSockets.WebSocketException or IOException or ObjectDisposedException
            or InvalidOperationException or OperationCanceledException)
        {
            // Only if the session still runs. After a reconnect it is refused: nothing of it is served, and dropping the new
            // connection would change nothing.
            if (ReferenceEquals(_endRequest, request) && _engine?.SessionId == sessionId)
            {
                _log.EndNotConfirmed();
                _socket?.Abort();
            }
        }
    }

    private static Frame EndFrame(string sessionId) =>
        new() { EndSession = new EndSession { SessionId = sessionId, Reason = "ended_by_customer" } };

    public async ValueTask DisposeAsync()
    {
        if (_socket is { } socket)
        {
            await socket.DisposeAsync().ConfigureAwait(false);
        }

        _engine?.EndSession();
        _engine?.Dispose();
        _identity?.Dispose();
    }

    // ------------------------------------------------------------------ enrollment

    /// <summary>
    /// Enrolls; retries connection problems, gives up when the token is rejected. Every attempt uses the same key: if the
    /// connection broke after the server registered the device but before its answer arrived, the server recognizes the
    /// device – with a new key, a token for one device was used up, and the agent gave up for good.
    /// </summary>
    private async Task<DeviceIdentity?> EnrollWithRetryAsync(CancellationToken cancellationToken)
    {
        var delay = _options.MinReconnectDelay;
        var key = DeviceIdentity.CreateKey();
        var enrolled = false;
        try
        {
            while (true)
            {
                _ui.OnStatusChanged(AgentStatus.Connecting, _options.ServerUri.Host);
                var (deviceId, error) = await EnrollAsync(key, cancellationToken).ConfigureAwait(false);
                if (deviceId is { } id)
                {
                    var identity = DeviceIdentity.FromKey(id, key);
                    enrolled = true; // the identity owns the key now
                    _store.Save(identity);
                    _log.Enrolled(id);
                    return identity;
                }

                if (error is ErrorCodes.AuthFailed or ErrorCodes.IpBlocked)
                {
                    _log.EnrollmentRefused(error);
                    _ui.OnStatusChanged(AgentStatus.Ended, error);
                    return null;
                }

                await WaitBeforeRetryAsync(delay, cancellationToken).ConfigureAwait(false);
                delay = TimeSpan.FromTicks(Math.Min(delay.Ticks * 2, _options.MaxReconnectDelay.Ticks));
            }
        }
        finally
        {
            if (!enrolled)
            {
                key.Dispose();
            }
        }
    }

    /// <summary>
    /// The computer's network changed (an address came or went: Wi-Fi joined, cable plugged in, VPN up, woken from
    /// sleep). A reconnect waiting out its delay – up to <see cref="DeviceAgentOptions.MaxReconnectDelay"/> – tries at
    /// once, so the device is online for the supporter again within seconds. Only that wait is cut short: waits for an
    /// approval or after a refusal are not. An open connection is checked: it usually died with the old address.
    /// </summary>
    public void NetworkChanged()
    {
        _socket?.CheckNow();
        lock (_retryGate)
        {
            _retryWait?.Cancel();
        }
    }

    private async Task WaitBeforeRetryAsync(TimeSpan delay, CancellationToken cancellationToken)
    {
        using var wait = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        lock (_retryGate)
        {
            _retryWait = wait;
        }

        try
        {
            await Task.Delay(RetryDelay.Jitter(delay), _timeProvider, wait.Token).ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested)
        {
            _log.NetworkChanged(); // try now
        }
        finally
        {
            lock (_retryGate)
            {
                _retryWait = null;
            }
        }
    }

    private async Task<(Guid? DeviceId, string? Error)> EnrollAsync(System.Security.Cryptography.ECDsa key, CancellationToken cancellationToken)
    {
        var (socket, _, error) = await HelloAsync(cancellationToken).ConfigureAwait(false);
        if (socket is null)
        {
            return (null, error);
        }

        await using (socket.ConfigureAwait(false))
        {
            var result = await SendAndReceiveAsync(socket, new Frame
            {
                Authenticate = new Authenticate
                {
                    Enrollment = new Enrollment
                    {
                        Token = _options.EnrollmentToken,
                        DevicePublicKey = ByteString.CopyFrom(key.ExportSubjectPublicKeyInfo()),
                        Machine = _options.Machine,
                    },
                },
            }, cancellationToken).ConfigureAwait(false);
            if (result is null)
            {
                _log.HandshakeDropped(_options.AgentEndpoint);
                return (null, ConnectionErrors.ServerUnreachable);
            }

            return result.AuthResult is { Ok: true } auth && Guid.TryParse(auth.PeerId, out var deviceId)
                ? (deviceId, null)
                : (null, result.Error?.Code ?? ErrorCodes.Internal);
        }
    }

    // ------------------------------------------------------------------ connection

    /// <summary>Connects and authenticates with the device key. Returns <c>null</c> on success, otherwise an error code.</summary>
    private async Task<string?> ConnectAsync(CancellationToken cancellationToken)
    {
        var (socket, ack, error) = await HelloAsync(cancellationToken).ConfigureAwait(false);
        if (socket is null)
        {
            return error;
        }

        var result = await SendAndReceiveAsync(socket, new Frame
        {
            Authenticate = new Authenticate
            {
                DeviceSignature = new DeviceSignature
                {
                    DeviceId = _identity!.DeviceId.ToString(),
                    Signature = ByteString.CopyFrom(_identity.Sign(ack!.Nonce.ToByteArray())),
                    MachineName = _options.Machine.MachineName,
                },
            },
        }, cancellationToken).ConfigureAwait(false);
        if (result?.AuthResult is not { Ok: true })
        {
            await socket.DisposeAsync().ConfigureAwait(false);
            if (result is null)
            {
                _log.HandshakeDropped(_options.AgentEndpoint);
                return ConnectionErrors.ServerUnreachable;
            }

            return result.Error?.Code ?? ErrorCodes.Internal;
        }

        _engine!.Attach(socket);
        var previous = Interlocked.Exchange(ref _socket, socket);
        if (previous is not null)
        {
            await previous.DisposeAsync().ConfigureAwait(false);
        }

        // Before anything reports "connected": the updater waits for this marker (ADR-0036).
        if (_options.UpdateHealthMarker is { } marker && !_reportedHealthy)
        {
            UpdateHealth.MarkConnected(marker, ProductInfo.BuildNumber);
            _reportedHealthy = true;
        }

        _ui.OnStatusChanged(AgentStatus.Idle, null);
        _log.Connected(_options.ServerUri.Host);
        return null;
    }

    /// <summary>
    /// Sends a handshake frame and returns the answer; <c>null</c> when the connection ended – before the answer or while
    /// sending (that throws, and would have escaped <see cref="RunAsync"/>).
    /// </summary>
    private static async Task<Frame?> SendAndReceiveAsync(FrameSocket socket, Frame frame, CancellationToken cancellationToken)
    {
        try
        {
            await socket.SendAsync(frame, cancellationToken).ConfigureAwait(false);
            return await socket.ReceiveAsync(cancellationToken).ConfigureAwait(false);
        }
        catch (Exception ex) when (ex is System.Net.WebSockets.WebSocketException or IOException or ObjectDisposedException)
        {
            return null;
        }
    }

    private async Task<(FrameSocket? Socket, HelloAck? Ack, string? Error)> HelloAsync(CancellationToken cancellationToken)
    {
        FrameSocket socket;
        try
        {
            socket = new FrameSocket(await _connector.ConnectAsync(_options.AgentEndpoint, cancellationToken).ConfigureAwait(false), FrameSocket.ClientIdleTimeout, _timeProvider);
        }
        catch (Exception ex) when (ex is System.Net.WebSockets.WebSocketException or HttpRequestException or IOException)
        {
            _log.ConnectFailed(_options.AgentEndpoint, ex); // TLS, DNS, proxy, firewall … – the reason is only here
            return (null, null, ErrorCodes.Internal);
        }

        // No frame at all – also a connection that ends while we send – is a dropped connection, not the server's answer:
        // logged as "refused: PROTOCOL_MISMATCH" it sent admins looking for a version problem.
        var ack = await SendAndReceiveAsync(socket, new Frame
        {
            Hello = new Hello
            {
                ProtocolMajor = ProtocolVersion.Major,
                ProtocolMinor = ProtocolVersion.Minor,
                Role = PeerRole.Agent,
                Platform = _options.Platform,
                ProductVersion = ProductInfo.Version,
                Capabilities = { _options.Capabilities, SessionRecorder.Capability, PeerCapabilities.ViewerResume },
            },
        }, cancellationToken).ConfigureAwait(false);
        if (ack?.BodyCase != Frame.BodyOneofCase.HelloAck)
        {
            await socket.DisposeAsync().ConfigureAwait(false);
            if (ack is null)
            {
                _log.HandshakeDropped(_options.AgentEndpoint);
                return (null, null, ConnectionErrors.ServerUnreachable);
            }

            var error = ack.Error?.Code ?? ErrorCodes.ProtocolMismatch;
            _log.ServerRefused(error);
            return (null, null, error);
        }

        return (socket, ack.HelloAck, null);
    }

    /// <summary>Idle presence and sessions on one connection, until it is lost. Returns the last error code the server sent.</summary>
    private async Task<string?> ServeAsync(CancellationToken cancellationToken)
    {
        var socket = _socket!;
        var engine = _engine!;
        string? lastError = null;
        _refusing = false;
        while (!cancellationToken.IsCancellationRequested)
        {
            var frame = await socket.ReceiveAsync(cancellationToken).ConfigureAwait(false);
            if (frame is null)
            {
                return lastError; // connection lost or closed by the server
            }

            // Answering (a Pong, a key exchange) fails when the connection just broke: a lost connection like a missing frame,
            // not an exception that stops the service.
            try
            {
                if (await RefuseEndedSessionAsync(socket, frame, cancellationToken).ConfigureAwait(false))
                {
                    continue;
                }

                string? ended = null;
                if (await engine.HandleAsync(frame, cancellationToken, reason => ended = reason).ConfigureAwait(false))
                {
                    if (frame.BodyCase == Frame.BodyOneofCase.SessionAssigned)
                    {
                        socket.Watch(true); // somebody is looking now
                    }

                    if (ended is not null)
                    {
                        socket.Watch(false);
                        engine.EndSession();
                        _interruptedSessionId = null;
                        ConfirmEnd();
                        _ui.OnStatusChanged(AgentStatus.Idle, ended);
                    }

                    continue;
                }

                switch (frame.BodyCase)
                {
                    case Frame.BodyOneofCase.Ping:
                        await socket.SendAsync(new Frame { Pong = new Pong { TimestampMs = frame.Ping.TimestampMs } }, cancellationToken).ConfigureAwait(false);
                        break;
                    case Frame.BodyOneofCase.Error:
                        // e.g. NOT_AUTHORIZED when an Admin disabled the device; the server closes the connection next.
                        lastError = frame.Error.Code;
                        _ui.OnStatusChanged(AgentStatus.Ended, frame.Error.Code);
                        break;
                    default:
                        break;
                }
            }
            catch (Exception ex) when (ex is System.Net.WebSockets.WebSocketException or IOException or ObjectDisposedException)
            {
                return lastError; // as for a missing frame
            }
        }

        return lastError;
    }

    /// <summary>
    /// Handles the frames of a session the user has ended while its end was not confirmed yet: when the server resumes it
    /// after a reconnect, the end is sent again, and nothing of it reaches the engine – no window, no consent question, no
    /// key exchange, no input. Returns <c>true</c> if the frame was handled here.
    /// </summary>
    private async Task<bool> RefuseEndedSessionAsync(FrameSocket socket, Frame frame, CancellationToken cancellationToken)
    {
        if (_endRequest is not { } request)
        {
            return false;
        }

        switch (frame.BodyCase)
        {
            case Frame.BodyOneofCase.SessionAssigned:
                _refusing = string.Equals(frame.SessionAssigned.SessionId, request.SessionId, StringComparison.OrdinalIgnoreCase);
                if (_refusing)
                {
                    _log.EndedSessionRefused(request.SessionId);
                    await socket.SendAsync(EndFrame(request.SessionId), cancellationToken).ConfigureAwait(false);
                    return true;
                }

                ConfirmEnd(); // the server has a new session: the old one is over
                return false;
            case Frame.BodyOneofCase.SessionState when _refusing:
                if (frame.SessionState.Status == SessionStatus.Ended)
                {
                    _refusing = false;
                    _interruptedSessionId = null;
                    ConfirmEnd();
                }

                return true;
            case Frame.BodyOneofCase.ViewerJoined or Frame.BodyOneofCase.ViewerLeft or Frame.BodyOneofCase.ConsentRequest
                or Frame.BodyOneofCase.KeyExchange or Frame.BodyOneofCase.SessionData:
                return _refusing;
            default:
                return false;
        }
    }

    private void ConfirmEnd()
    {
        _endRequest?.Confirmed.TrySetResult();
        _endRequest = null;
    }

    private sealed class EndRequest(string sessionId)
    {
        public string SessionId { get; } = sessionId;

        public TaskCompletionSource Confirmed { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
    }
}
