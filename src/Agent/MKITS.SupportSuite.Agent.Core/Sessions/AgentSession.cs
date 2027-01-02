// SPDX-License-Identifier: AGPL-3.0-only
// Copyright (C) MK-ITSolutions and contributors

using MKITS.SupportSuite.Common.Timing;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using MKITS.SupportSuite.Agent.Core.Features;
using MKITS.SupportSuite.Agent.Core.Logging;
using MKITS.SupportSuite.Agent.Core.Recording;
using MKITS.SupportSuite.Common;
using MKITS.SupportSuite.Common.Protocol;
using MKITS.SupportSuite.Common.Protocol.V0;
using MKITS.SupportSuite.Common.Transport;

namespace MKITS.SupportSuite.Agent.Core.Sessions;

/// <summary>Why <see cref="AgentSession.RunAsync"/> returned.</summary>
/// <param name="EndReason">Server end reason (e.g. <c>ended_by_supporter</c>) when the session ended normally.</param>
/// <param name="ErrorCode">One of <see cref="ErrorCodes"/> when the server refused or the connection could not be restored.</param>
public sealed record AgentSessionResult(string? EndReason, string? ErrorCode)
{
    public bool Succeeded => ErrorCode is null;
}

/// <summary>
/// One ad-hoc support session from the agent's point of view (docs/protocol.md, docs/session-lifecycle.md):
/// handshake and authentication with the session code and resuming after a short connection loss. The session
/// itself (consent, keys, payloads) is handled by <see cref="SessionEngine"/>.
/// </summary>
public sealed class AgentSession : ISessionContext, IAsyncDisposable
{
    /// <summary>How long ending waits for the server at most.</summary>
    internal static readonly TimeSpan EndTimeout = TimeSpan.FromSeconds(5);

    private readonly AgentSessionOptions _options;
    private readonly ILogger _log;
    private readonly IWebSocketConnector _connector;
    private readonly IAgentUserInterface _ui;
    private readonly SessionEngine _engine;
    private readonly TimeProvider _timeProvider;
    private readonly CancellationTokenSource _stop = new();
    private readonly TaskCompletionSource _endedByServer = new(TaskCreationOptions.RunContinuationsAsynchronously);
    private FrameSocket? _socket;
    private string? _resumeToken;
    private string? _endReason;

    public AgentSession(
        AgentSessionOptions options,
        IWebSocketConnector connector,
        IAgentUserInterface ui,
        IEnumerable<ISessionChannelHandler> handlers,
        TimeProvider? timeProvider = null)
    {
        ArgumentNullException.ThrowIfNull(options);
        ArgumentNullException.ThrowIfNull(connector);
        ArgumentNullException.ThrowIfNull(ui);
        ArgumentNullException.ThrowIfNull(handlers);

        _options = options;
        _connector = connector;
        _ui = ui;
        var handlerList = handlers.ToList();

        // Recording stills come from the screen handler's source (ADR-0031); without one, recordings have no images.
        _engine = new SessionEngine(
            ui, handlerList, options.ServerUri.Host, logger: options.LoggerFactory?.CreateLogger<SessionEngine>(),
            recordingStills: RecordingStills.From(handlerList), timeProvider: timeProvider, requireConsent: true);
        _log = (ILogger?)options.LoggerFactory?.CreateLogger<AgentSession>() ?? NullLogger.Instance;
        _timeProvider = timeProvider ?? TimeProvider.System;
    }

    /// <summary>The server accepted the code (it cannot be used again).</summary>
    public bool WasConnected => _resumeToken is not null;

    /// <summary>Server-assigned session id (after authentication).</summary>
    public string? SessionId => _engine.SessionId;

    /// <summary>
    /// Connects, authenticates with the code and runs until the session ends, the user ends it
    /// (<see cref="EndAsync"/>) or the connection cannot be restored.
    /// </summary>
    public async Task<AgentSessionResult> RunAsync(CancellationToken cancellationToken)
    {
        using var linked = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken, _stop.Token);
        using var network = NetworkWatch.Subscribe(() => _socket?.CheckNow());
        try
        {
            return await RunCoreAsync(linked.Token).ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (_stop.IsCancellationRequested && !cancellationToken.IsCancellationRequested)
        {
            // Ended by the user while connecting or reconnecting: a normal end, or the window would go on saying "connecting".
            _endedByServer.TrySetResult();
            _ui.OnStatusChanged(AgentStatus.Ended, _endReason);
            return new AgentSessionResult(_endReason ?? "ended_by_customer", null);
        }
    }

    private async Task<AgentSessionResult> RunCoreAsync(CancellationToken token)
    {
        _ui.OnStatusChanged(AgentStatus.Connecting, _options.ServerUri.Host);
        var first = await ConnectAndAuthenticateAsync(resume: false, token).ConfigureAwait(false);
        if (first is not null)
        {
            token.ThrowIfCancellationRequested(); // ended by the user in the meantime: a normal end, no error
            _ui.OnStatusChanged(AgentStatus.Ended, first);
            return new AgentSessionResult(null, first);
        }

        while (true)
        {
            var closedNormally = await ReceiveLoopAsync(token).ConfigureAwait(false);
            if (closedNormally || token.IsCancellationRequested)
            {
                _endedByServer.TrySetResult();
                _ui.OnStatusChanged(AgentStatus.Ended, _endReason);
                return new AgentSessionResult(_endReason ?? "ended_by_customer", null);
            }

            // Connection lost: keys are bound to the old connection's viewers; the server will re-announce them.
            _engine.ResetViewers();
            _ui.OnStatusChanged(AgentStatus.Reconnecting, null);
            var error = await ReconnectAsync(token).ConfigureAwait(false);
            if (error is not null)
            {
                token.ThrowIfCancellationRequested();
                _ui.OnStatusChanged(AgentStatus.Ended, error);
                return new AgentSessionResult(null, error);
            }
        }
    }

    /// <summary>
    /// The end user clicked "End session" (always available). Tells the server and waits briefly for its
    /// confirmation, so supporters see a clean end instead of a connection loss.
    /// </summary>
    public async Task EndAsync()
    {
        _endReason ??= "ended_by_customer";
        if (_socket is { } socket && _engine.SessionId is { } sessionId)
        {
            // One limit for both: on a dead connection the send itself can hang (or wait behind one that does), and the
            // session has to end all the same.
            using var limit = new CancellationTokenSource(EndTimeout, _timeProvider);
            try
            {
                await socket.SendAsync(new Frame { EndSession = new EndSession { SessionId = sessionId, Reason = "ended_by_customer" } }, limit.Token).ConfigureAwait(false);
                await _endedByServer.Task.WaitAsync(limit.Token).ConfigureAwait(false);
            }
            catch (Exception ex) when (ex is System.Net.WebSockets.WebSocketException or IOException or ObjectDisposedException or InvalidOperationException or OperationCanceledException)
            {
                // the connection is gone anyway
            }
        }

        try
        {
            await _stop.CancelAsync().ConfigureAwait(false);
        }
        catch (ObjectDisposedException)
        {
            // the session ended by itself in the meantime
        }
    }

    /// <inheritdoc />
    public IReadOnlyCollection<string> ReadyViewerIds => _engine.ReadyViewerIds;

    /// <inheritdoc />
    public IReadOnlyCollection<string> ReadyViewerIdsWith(Common.Protocol.ViewerPermissions required) => _engine.ReadyViewerIdsWith(required);

    /// <inheritdoc />
    public Common.Protocol.ViewerPermissions PermissionsOf(string viewerId) => _engine.PermissionsOf(viewerId);

    /// <inheritdoc />
    public string? DisplayNameOf(string viewerId) => _engine.DisplayNameOf(viewerId);

    /// <inheritdoc />
    public Task SendAsync(string? viewerId, SessionPayload payload, CancellationToken cancellationToken) =>
        _engine.SendAsync(viewerId, payload, cancellationToken);

    public async ValueTask DisposeAsync()
    {
        // Forget viewers and stop a recording first: its last chunks may still get out on the open connection.
        _engine.EndSession();
        _engine.Dispose();
        await _stop.CancelAsync().ConfigureAwait(false);
        if (_socket is { } socket)
        {
            await socket.DisposeAsync().ConfigureAwait(false);
        }

        _stop.Dispose();
    }

    // ------------------------------------------------------------------ connection

    /// <summary>Returns <c>null</c> on success, otherwise an error code.</summary>
    private async Task<string?> ConnectAndAuthenticateAsync(bool resume, CancellationToken cancellationToken)
    {
        FrameSocket socket;
        try
        {
            socket = new FrameSocket(await _connector.ConnectAsync(_options.AgentEndpoint, cancellationToken).ConfigureAwait(false), FrameSocket.ClientIdleTimeout, _timeProvider);
        }
        catch (Exception ex) when (ex is System.Net.WebSockets.WebSocketException or HttpRequestException or IOException
            or System.Security.Authentication.AuthenticationException)
        {
            _log.ConnectFailed(_options.AgentEndpoint, ex);
            return ConnectionErrors.Classify(ex);
        }

        // A connection that ends during the handshake – before an answer, or while we send – is a connection problem.
        Frame? result;
        try
        {
            await socket.SendAsync(new Frame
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

            // No frame at all (the connection dropped or went idle) is a connection problem, not the server's answer: it must
            // neither read as a version mismatch nor as a refused code or resume token (which would stop the retries).
            var ack = await socket.ReceiveAsync(cancellationToken).ConfigureAwait(false);
            if (ack?.BodyCase != Frame.BodyOneofCase.HelloAck)
            {
                await socket.DisposeAsync().ConfigureAwait(false);
                if (ack is null)
                {
                    _log.HandshakeDropped(_options.AgentEndpoint);
                    return ConnectionErrors.ServerUnreachable;
                }

                return ack.Error?.Code ?? ErrorCodes.ProtocolMismatch;
            }

            var authenticate = resume
                ? new Authenticate { Resume = new Resume { SessionId = _engine.SessionId, Token = _resumeToken } }
                : new Authenticate { AdHocCode = new AdHocCode { Code = _options.Code, Machine = _options.Machine } };
            await socket.SendAsync(new Frame { Authenticate = authenticate }, cancellationToken).ConfigureAwait(false);

            result = await socket.ReceiveAsync(cancellationToken).ConfigureAwait(false);
            if (result?.BodyCase != Frame.BodyOneofCase.AuthResult || !result.AuthResult.Ok)
            {
                await socket.DisposeAsync().ConfigureAwait(false);
                if (result is null)
                {
                    _log.HandshakeDropped(_options.AgentEndpoint);
                    return ConnectionErrors.ServerUnreachable;
                }

                return result.Error?.Code ?? ErrorCodes.AuthFailed;
            }
        }
        catch (Exception ex) when (ex is System.Net.WebSockets.WebSocketException or IOException or ObjectDisposedException)
        {
            await socket.DisposeAsync().ConfigureAwait(false);
            _log.HandshakeDropped(_options.AgentEndpoint);
            return ConnectionErrors.ServerUnreachable;
        }
        catch (OperationCanceledException)
        {
            await socket.DisposeAsync().ConfigureAwait(false); // ended by the user during the handshake
            throw;
        }

        _resumeToken = result!.AuthResult.ResumeToken;
        socket.Watch(true);
        _engine.Attach(socket);
        var previous = Interlocked.Exchange(ref _socket, socket);
        if (previous is not null)
        {
            await previous.DisposeAsync().ConfigureAwait(false);
        }

        return null;
    }

    private async Task<string?> ReconnectAsync(CancellationToken cancellationToken)
    {
        if (_engine.SessionId is null || _resumeToken is null)
        {
            return ErrorCodes.AuthFailed; // lost before the session was assigned – a resume can never succeed
        }

        var deadline = _timeProvider.GetSteadyTime() + _options.ReconnectWindow;
        var delay = TimeSpan.FromSeconds(1);
        string? lastError = ErrorCodes.Internal;

        while (_timeProvider.GetSteadyTime() < deadline && !cancellationToken.IsCancellationRequested)
        {
            lastError = await ConnectAndAuthenticateAsync(resume: true, cancellationToken).ConfigureAwait(false);
            if (lastError is null)
            {
                return null;
            }

            if (lastError is ErrorCodes.AuthFailed or ErrorCodes.SessionEnded)
            {
                return lastError; // the session is gone – retrying cannot help
            }

            await Task.Delay(RetryDelay.Jitter(delay), _timeProvider, cancellationToken).ConfigureAwait(false);
            delay = TimeSpan.FromTicks(Math.Min(delay.Ticks * 2, TimeSpan.FromSeconds(10).Ticks));
        }

        return lastError ?? ErrorCodes.Internal;
    }

    // ------------------------------------------------------------------ receive

    /// <summary>Returns <c>true</c> when the session ended (normally or by error), <c>false</c> on connection loss.</summary>
    private async Task<bool> ReceiveLoopAsync(CancellationToken cancellationToken)
    {
        var socket = _socket!;
        while (!cancellationToken.IsCancellationRequested)
        {
            Frame? frame;
            try
            {
                frame = await socket.ReceiveAsync(cancellationToken).ConfigureAwait(false);
            }
            catch (OperationCanceledException)
            {
                return true;
            }

            if (frame is null)
            {
                return _endReason is not null;
            }

            // Answering (a Pong, a key exchange) fails when the connection just broke: a lost connection like a missing frame,
            // not an exception that ends the session (and the ad-hoc window).
            try
            {
                string? ended = null;
                if (await _engine.HandleAsync(frame, cancellationToken, reason => ended = reason).ConfigureAwait(false))
                {
                    if (ended is not null)
                    {
                        _endReason = ended;
                        return true;
                    }

                    continue;
                }

                switch (frame.BodyCase)
                {
                    case Frame.BodyOneofCase.Ping:
                        await socket.SendAsync(new Frame { Pong = new Pong { TimestampMs = frame.Ping.TimestampMs } }, cancellationToken).ConfigureAwait(false);
                        break;
                    case Frame.BodyOneofCase.Error:
                        _endReason = frame.Error.Code;
                        return true;
                    default:
                        break; // unknown or irrelevant frames are ignored (forward compatibility)
                }
            }
            catch (Exception ex) when (ex is System.Net.WebSockets.WebSocketException or IOException or ObjectDisposedException)
            {
                return _endReason is not null; // as for a missing frame
            }
        }

        return true;
    }
}
