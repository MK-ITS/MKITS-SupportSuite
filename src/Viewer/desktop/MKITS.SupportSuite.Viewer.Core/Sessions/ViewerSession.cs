// SPDX-License-Identifier: AGPL-3.0-only
// Copyright (C) MK-ITSolutions and contributors

using System.Net.WebSockets;
using System.Security.Cryptography;
using Google.Protobuf;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using MKITS.SupportSuite.Common;
using MKITS.SupportSuite.Common.Crypto;
using MKITS.SupportSuite.Common.Protocol;
using MKITS.SupportSuite.Common.Protocol.V0;
using MKITS.SupportSuite.Common.Transport;
using MKITS.SupportSuite.Common.Viewer;
using MKITS.SupportSuite.Viewer.Core.Logging;

namespace MKITS.SupportSuite.Viewer.Core.Sessions;

/// <summary>
/// The supporter's side of one session in the native viewer (docs/protocol.md, ADR-0032) – the same behaviour as the
/// browser viewer's <c>session.ts</c>: handshake with the one-time viewer ticket from the launch link, a fresh E2E key
/// exchange whenever the session becomes active, the device-signature check for permanent devices, then encrypted
/// payloads in both directions. The server never sees plaintext payloads.
/// </summary>
/// <remarks>
/// A ticket is valid once, so a session runs once. After a lost connection it comes back by itself with the server's resume
/// token, for <see cref="ReconnectWindow"/>; later the supporter reopens it from the browser.
/// </remarks>
public sealed class ViewerSession : IAsyncDisposable
{
    /// <summary>End reason sent when the supporter ends the session.</summary>
    public const string EndedBySupporter = "ended_by_supporter";

    /// <summary>How long the server may take to confirm the end of the session.</summary>
    internal static readonly TimeSpan EndTimeout = TimeSpan.FromSeconds(8);

    /// <summary>How long a lost connection is tried to be replaced (as long as the browser viewer does).</summary>
    internal static readonly TimeSpan ReconnectWindow = TimeSpan.FromMinutes(3);

    /// <summary>Waits between the attempts; the last one repeats.</summary>
    private static readonly TimeSpan[] ReconnectDelays =
        [TimeSpan.FromSeconds(1), TimeSpan.FromSeconds(2), TimeSpan.FromSeconds(5), TimeSpan.FromSeconds(10), TimeSpan.FromSeconds(15)];

    private static readonly TimeSpan DisposeWait = TimeSpan.FromSeconds(5);

    private readonly ViewerLaunchLink _launch;
    private readonly IWebSocketConnector _connector;
    private readonly IViewerSessionEvents _events;
    private readonly string _platform;
    private readonly ILogger _log;
    private readonly string _sessionId;
    private readonly TimeProvider _timeProvider;
    private readonly Lock _retryGate = new();
    private CancellationTokenSource? _retryWait;

    /// <summary>From the last <c>AuthResult</c>; <c>null</c> before the first and with a server that has none (before 0.9).</summary>
    private string? _resumeToken;

    /// <summary>The last list of this connection (used by the receive loop only).</summary>
    private ParticipantsView? _participants;

    // Held while encrypting and sending (sequence numbers must reach the wire in order) and while the cipher is
    // replaced, so a cipher is never disposed while it is in use.
    private readonly SemaphoreSlim _sendLock = new(1, 1);
    private readonly CancellationTokenSource _stop = new();
    private readonly TaskCompletionSource _loopDone = new(TaskCreationOptions.RunContinuationsAsynchronously);
    private FrameSocket? _socket;
    private E2EKeyPair? _keyPair;
    private SessionCipher? _cipher;
    private volatile SessionStatus _status;
    private int _started;
    private int _authenticated;
    private int _endRequested;
    private int _disposed;
    private string? _endReason;
    private string? _lastError;

    /// <param name="launch">The validated launch link (server, session, ticket, device key).</param>
    /// <param name="connector">Opens the WebSocket (<see cref="ClientWebSocketConnector"/> in production).</param>
    /// <param name="events">The UI.</param>
    /// <param name="platform">Sent in <c>Hello.platform</c>, e.g. <c>windows</c> or <c>linux</c>.</param>
    /// <param name="logger">Optional logger.</param>
    /// <param name="timeProvider">The clock.</param>
    public ViewerSession(
        ViewerLaunchLink launch, IWebSocketConnector connector, IViewerSessionEvents events, string platform,
        ILogger<ViewerSession>? logger = null, TimeProvider? timeProvider = null)
    {
        ArgumentNullException.ThrowIfNull(launch);
        ArgumentNullException.ThrowIfNull(connector);
        ArgumentNullException.ThrowIfNull(events);
        ArgumentException.ThrowIfNullOrEmpty(platform);

        _launch = launch;
        _connector = connector;
        _events = events;
        _platform = platform;
        _log = (ILogger?)logger ?? NullLogger.Instance;
        _timeProvider = timeProvider ?? TimeProvider.System;
        _sessionId = launch.SessionId.ToString(); // the wire form the agent and the browser use ("D", lower case)
    }

    /// <summary>The last state the server reported.</summary>
    public SessionStatus Status => _status;

    /// <summary><c>true</c> once the key exchange finished and payloads can be sent.</summary>
    public bool IsReady => Volatile.Read(ref _cipher) is not null;

    /// <summary>This viewer's id on the relay (after authentication).</summary>
    public string? ViewerId { get; private set; }

    /// <summary>
    /// Connects, authenticates with the ticket and runs until the session ends, the connection is lost for good or
    /// <paramref name="cancellationToken"/> (or <see cref="DisposeAsync"/>) stops it. Call once.
    /// </summary>
    public async Task<ViewerSessionResult> RunAsync(CancellationToken cancellationToken)
    {
        if (Interlocked.Exchange(ref _started, 1) != 0)
        {
            throw new InvalidOperationException("A viewer session runs once; its ticket is single-use.");
        }

        try
        {
            using var linked = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken, _stop.Token);
            using var network = NetworkWatch.Subscribe(OnNetworkChanged);
            return await RunCoreAsync(linked.Token).ConfigureAwait(false);
        }
        catch (Exception ex) when (ex is OperationCanceledException or ObjectDisposedException)
        {
            return new ViewerSessionResult(_endReason, null); // closed locally (cancelled or disposed)
        }
        finally
        {
            await CloseSessionPlaneAsync().ConfigureAwait(false);
            _loopDone.TrySetResult();
        }
    }

    /// <summary>
    /// Encrypts and sends a payload to the agent. Returns <c>false</c> (and drops it) before the key exchange is complete
    /// or after the connection closed.
    /// </summary>
    public async Task<bool> SendAsync(SessionPayload payload, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(payload);

        var channel = (uint)PayloadChannels.For(payload);
        if (channel == 0)
        {
            throw new ArgumentException("The payload has no session channel.", nameof(payload));
        }

        var plaintext = payload.ToByteArray();
        if (plaintext.Length > FrameCodec.MaxPayloadSize)
        {
            return false; // the relay would close the connection; callers check sizes they can explain (clipboard)
        }

        await _sendLock.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            if (_cipher is not { } cipher || _socket is not { } socket)
            {
                return false;
            }

            var (sequence, ciphertext) = cipher.Encrypt(channel, plaintext);
            await socket.SendAsync(new Frame
            {
                SessionData = new SessionData { SessionId = _sessionId, Channel = channel, Sequence = sequence, Ciphertext = ByteString.CopyFrom(ciphertext) },
            }, cancellationToken).ConfigureAwait(false);
            return true;
        }
        catch (Exception ex) when (ex is WebSocketException or IOException or ObjectDisposedException)
        {
            return false; // the connection is gone; the receive loop reports it
        }
        finally
        {
            _sendLock.Release();
        }
    }

    /// <summary>
    /// Asks for mouse and keyboard; the answer is <see cref="IViewerSessionEvents.OnParticipantsChanged"/>. Without a
    /// connection nothing happens.
    /// </summary>
    public async Task TakeControlAsync(CancellationToken cancellationToken)
    {
        if (_socket is not { } socket || Interlocked.CompareExchange(ref _authenticated, 0, 0) == 0)
        {
            return;
        }

        try
        {
            await socket.SendAsync(new Frame { TakeControl = new TakeControl { SessionId = _sessionId } }, cancellationToken).ConfigureAwait(false);
        }
        catch (Exception ex) when (ex is WebSocketException or IOException or ObjectDisposedException)
        {
            // just lost: the receive loop reconnects, and the button is there again
        }
    }

    /// <summary>
    /// Ends the session for everyone (supporter action). The server confirms with the <c>Ended</c> state; without that
    /// within <see cref="EndTimeout"/> the connection is dead and is dropped; the wish is repeated on the next one.
    /// </summary>
    public async Task EndAsync(CancellationToken cancellationToken)
    {
        // During the handshake the server refuses anything but Hello and Authenticate: remembered, and sent right after it.
        Interlocked.Exchange(ref _endRequested, 1);
        if (_socket is not { } socket)
        {
            RetryNow();
            return;
        }

        try
        {
            using var limit = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
            limit.CancelAfter(EndTimeout);
            if (Interlocked.CompareExchange(ref _authenticated, 0, 0) != 0)
            {
                await SendEndAsync(socket, limit.Token).ConfigureAwait(false);
            }

            await _loopDone.Task.WaitAsync(limit.Token).ConfigureAwait(false);
        }
        catch (OperationCanceledException)
        {
            if (!cancellationToken.IsCancellationRequested)
            {
                socket.Abort(); // not confirmed
            }
        }
        catch (Exception ex) when (ex is WebSocketException or IOException or ObjectDisposedException)
        {
            // the connection is gone anyway
        }
    }

    private Task SendEndAsync(FrameSocket socket, CancellationToken cancellationToken) =>
        socket.SendAsync(new Frame { EndSession = new EndSession { SessionId = _sessionId, Reason = EndedBySupporter } }, cancellationToken);

    /// <summary>Leaves the session (without ending it for others) and releases keys and the connection.</summary>
    public async ValueTask DisposeAsync()
    {
        if (Interlocked.Exchange(ref _disposed, 1) != 0)
        {
            return;
        }

        await _stop.CancelAsync().ConfigureAwait(false);
        if (Volatile.Read(ref _started) != 0)
        {
            try
            {
                await _loopDone.Task.WaitAsync(DisposeWait).ConfigureAwait(false);
            }
            catch (TimeoutException)
            {
                // a UI callback blocks the loop; release anyway – the loop then ends on the disposed connection
            }
        }

        await CloseSessionPlaneAsync().ConfigureAwait(false);
        if (Interlocked.Exchange(ref _socket, null) is { } socket)
        {
            await socket.DisposeAsync().ConfigureAwait(false);
        }

        _stop.Dispose();
        _sendLock.Dispose();
    }

    // ------------------------------------------------------------------ connection

    /// <summary>
    /// Connects with the ticket. A connection that is lost later is replaced: the supporter keeps the window, and the
    /// customer is not asked again.
    /// </summary>
    private async Task<ViewerSessionResult> RunCoreAsync(CancellationToken cancellationToken)
    {
        var result = await ConnectAndServeAsync(cancellationToken).ConfigureAwait(false);
        while (IsLost(result) && _resumeToken is not null)
        {
            await CloseSessionPlaneAsync().ConfigureAwait(false); // the next connection has its own keys
            _events.OnReconnecting();
            result = await ReconnectAsync(cancellationToken).ConfigureAwait(false);
        }

        return result;
    }

    private static bool IsLost(ViewerSessionResult result) =>
        result.ErrorCode is ViewerErrors.ConnectionLost or ViewerErrors.ConnectionFailed;

    /// <summary>
    /// Tries until a connection worked (and ended again), the server refuses or <see cref="ReconnectWindow"/> is over.
    /// </summary>
    private async Task<ViewerSessionResult> ReconnectAsync(CancellationToken cancellationToken)
    {
        var lostAt = _timeProvider.GetTimestamp();
        for (var attempt = 0; _timeProvider.GetElapsedTime(lostAt) < ReconnectWindow; attempt++)
        {
            await WaitBeforeRetryAsync(ReconnectDelays[Math.Min(attempt, ReconnectDelays.Length - 1)], cancellationToken).ConfigureAwait(false);
            var token = _resumeToken;
            var result = await ConnectAndServeAsync(cancellationToken).ConfigureAwait(false);
            if (result.ErrorCode == ErrorCodes.AuthFailed)
            {
                break; // too late, or the server restarted: "Open again" gets a new ticket
            }

            if (!IsLost(result) || _resumeToken != token)
            {
                return result; // over, or connected in between and lost again
            }
        }

        _resumeToken = null;
        return new ViewerSessionResult(null, ViewerErrors.ConnectionLost);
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
            await Task.Delay(delay, _timeProvider, wait.Token).ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested)
        {
            // try now
        }
        finally
        {
            lock (_retryGate)
            {
                _retryWait = null;
            }
        }
    }

    /// <summary>Does not sit out the rest of a wait: the network is back, or the supporter wants to end the session.</summary>
    private void RetryNow()
    {
        lock (_retryGate)
        {
            _retryWait?.Cancel();
        }
    }

    private void OnNetworkChanged()
    {
        if (Interlocked.CompareExchange(ref _authenticated, 0, 0) != 0)
        {
            _socket?.CheckNow(); // not during the handshake: the server would refuse the question
        }

        RetryNow();
    }

    /// <summary>One connection from the handshake to its end.</summary>
    private async Task<ViewerSessionResult> ConnectAndServeAsync(CancellationToken cancellationToken)
    {
        FrameSocket socket;
        try
        {
            socket = new FrameSocket(await _connector.ConnectAsync(_launch.ViewerEndpoint, cancellationToken).ConfigureAwait(false), FrameSocket.ClientIdleTimeout, _timeProvider);
        }
        catch (Exception ex) when (ex is WebSocketException or HttpRequestException or IOException)
        {
            _log.ConnectFailed(_launch.ViewerEndpoint, ex);
            return new ViewerSessionResult(null, ViewerErrors.ConnectionFailed);
        }

        _socket = socket;
        _participants = null;
        try
        {
            return await ServeAsync(socket, cancellationToken).ConfigureAwait(false);
        }
        finally
        {
            Interlocked.Exchange(ref _authenticated, 0);
            if (Interlocked.CompareExchange(ref _socket, null, socket) == socket)
            {
                await socket.DisposeAsync().ConfigureAwait(false);
            }
        }
    }

    private async Task<ViewerSessionResult> ServeAsync(FrameSocket socket, CancellationToken cancellationToken)
    {
        string? refused;
        try
        {
            refused = await HandshakeAsync(socket, cancellationToken).ConfigureAwait(false);
            if (refused is null)
            {
                socket.Watch(true);
                Interlocked.Exchange(ref _authenticated, 1);
                if (Interlocked.CompareExchange(ref _endRequested, 0, 0) != 0)
                {
                    await SendEndAsync(socket, cancellationToken).ConfigureAwait(false); // twice at worst: the server ignores the second
                }
            }
        }
        catch (Exception ex) when (ex is WebSocketException or IOException or ObjectDisposedException)
        {
            refused = ViewerErrors.ConnectionLost; // the connection ended while we sent
        }

        if (refused == ViewerErrors.ConnectionLost)
        {
            _log.HandshakeDropped(_launch.ViewerEndpoint);
            return new ViewerSessionResult(null, refused);
        }

        if (refused is not null)
        {
            _log.ServerRefused(refused);
            return new ViewerSessionResult(null, refused);
        }

        _log.Joined(_launch.SessionId);
        while (true)
        {
            var frame = await socket.ReceiveAsync(cancellationToken).ConfigureAwait(false);
            bool ended;
            try
            {
                ended = frame is not null && await HandleAsync(socket, frame, cancellationToken).ConfigureAwait(false);
            }
            catch (Exception ex) when (ex is WebSocketException or IOException or ObjectDisposedException)
            {
                frame = null; // answering (a Pong, the key exchange) failed: the connection just broke
                ended = false;
            }

            if (frame is null)
            {
                _log.Closed();
                return _endReason is not null
                    ? new ViewerSessionResult(_endReason, null)
                    : new ViewerSessionResult(null, _lastError ?? ViewerErrors.ConnectionLost);
            }

            if (ended)
            {
                return new ViewerSessionResult(_endReason, null);
            }
        }
    }

    /// <summary>Hello and ticket authentication. Returns <c>null</c> on success, otherwise the error code.</summary>
    private async Task<string?> HandshakeAsync(FrameSocket socket, CancellationToken cancellationToken)
    {
        await socket.SendAsync(new Frame
        {
            Hello = new Hello
            {
                ProtocolMajor = ProtocolVersion.Major,
                ProtocolMinor = ProtocolVersion.Minor,
                Role = PeerRole.Viewer,
                Platform = _platform,
                ProductVersion = ProductInfo.Version,
            },
        }, cancellationToken).ConfigureAwait(false);

        // No frame at all is a dropped connection, not the server's answer: shown as "this viewer version does not match"
        // or "the link is no longer valid" it sent the supporter the wrong way – lost connections offer "Open again".
        var ack = await ReceiveSkippingPingsAsync(socket, cancellationToken).ConfigureAwait(false);
        if (ack?.BodyCase != Frame.BodyOneofCase.HelloAck)
        {
            return ack is null ? ViewerErrors.ConnectionLost : ack.Error?.Code ?? ErrorCodes.ProtocolMismatch;
        }

        var authenticate = _resumeToken is { } token
            ? new Authenticate { Resume = new Resume { SessionId = _sessionId, Token = token } }
            : new Authenticate { ViewerTicket = new ViewerTicket { Ticket = _launch.Ticket } };
        await socket.SendAsync(new Frame { Authenticate = authenticate }, cancellationToken).ConfigureAwait(false);
        var result = await ReceiveSkippingPingsAsync(socket, cancellationToken).ConfigureAwait(false);
        if (result?.BodyCase != Frame.BodyOneofCase.AuthResult || !result.AuthResult.Ok)
        {
            return result is null ? ViewerErrors.ConnectionLost : result.Error?.Code ?? ErrorCodes.AuthFailed;
        }

        ViewerId = result.AuthResult.PeerId;
        _resumeToken = result.AuthResult.ResumeToken is { Length: > 0 } next ? next : null;
        return null;
    }

    private static async Task<Frame?> ReceiveSkippingPingsAsync(FrameSocket socket, CancellationToken cancellationToken)
    {
        while (true)
        {
            var frame = await socket.ReceiveAsync(cancellationToken).ConfigureAwait(false);
            if (frame?.BodyCase != Frame.BodyOneofCase.Ping)
            {
                return frame;
            }

            await socket.SendAsync(new Frame { Pong = new Pong { TimestampMs = frame.Ping.TimestampMs } }, cancellationToken).ConfigureAwait(false);
        }
    }

    // ------------------------------------------------------------------ receive

    /// <summary>Handles one frame; returns <c>true</c> when the session ended.</summary>
    private async Task<bool> HandleAsync(FrameSocket socket, Frame frame, CancellationToken cancellationToken)
    {
        switch (frame.BodyCase)
        {
            case Frame.BodyOneofCase.SessionState:
                return await OnStateAsync(socket, frame.SessionState, cancellationToken).ConfigureAwait(false);
            case Frame.BodyOneofCase.SessionParticipants:
                if (ParticipantsView.From(frame.SessionParticipants, ViewerId ?? string.Empty, _participants) is { } participants)
                {
                    _participants = participants;
                    _events.OnParticipantsChanged(participants);
                }

                break;
            case Frame.BodyOneofCase.KeyExchange:
                await OnKeyExchangeAsync(frame.KeyExchange, cancellationToken).ConfigureAwait(false);
                break;
            case Frame.BodyOneofCase.SessionData:
                OnSessionData(frame.SessionData);
                break;
            case Frame.BodyOneofCase.Ping:
                await socket.SendAsync(new Frame { Pong = new Pong { TimestampMs = frame.Ping.TimestampMs } }, cancellationToken).ConfigureAwait(false);
                break;
            case Frame.BodyOneofCase.Error:
                _lastError = frame.Error.Code;
                _log.ServerError(frame.Error.Code);
                _events.OnError(frame.Error.Code);
                break;
            default:
                break; // unknown or irrelevant frames are ignored (forward compatibility)
        }

        return false;
    }

    private async Task<bool> OnStateAsync(FrameSocket socket, SessionState state, CancellationToken cancellationToken)
    {
        _status = state.Status;
        _log.StateChanged(state.Status);

        // Every state change invalidates the keys; ACTIVE (consent granted, or the agent is back after a reconnect and
        // lost its keys) starts a fresh key exchange – old keys are never reused.
        await ReplaceCipherAsync(null, cancellationToken).ConfigureAwait(false);
        Interlocked.Exchange(ref _keyPair, null)?.Dispose();

        var ended = state.Status == SessionStatus.Ended;
        if (ended)
        {
            _endReason = string.IsNullOrEmpty(state.EndReason) ? "ended" : state.EndReason;
        }

        _events.OnStatusChanged(state.Status, string.IsNullOrEmpty(state.EndReason) ? null : state.EndReason);

        if (state.Status == SessionStatus.Active)
        {
            var keyPair = new E2EKeyPair();
            _keyPair = keyPair;
            await socket.SendAsync(new Frame
            {
                KeyExchange = new KeyExchange { SessionId = _sessionId, EphemeralPublicKey = ByteString.CopyFrom(keyPair.PublicKey) },
            }, cancellationToken).ConfigureAwait(false);
        }

        return ended;
    }

    private async Task OnKeyExchangeAsync(KeyExchange exchange, CancellationToken cancellationToken)
    {
        // Only the answer to our own, current request counts; anything else (duplicates, unsolicited) is ignored.
        using var own = Interlocked.Exchange(ref _keyPair, null);
        if (own is null)
        {
            return;
        }

        var agentKey = exchange.EphemeralPublicKey.ToByteArray();
        if (_launch.DeviceKey is { } deviceKey && !DeviceSignatures.Verify(deviceKey, agentKey, exchange.DeviceSignature.Span))
        {
            // Not the enrolled device (or a man in the middle): never talk to it.
            _log.DeviceSignatureInvalid();
            _lastError = ViewerErrors.DeviceSignatureInvalid; // final: no reconnect to it either
            _events.OnError(ViewerErrors.DeviceSignatureInvalid);
            return;
        }

        var ownKey = own.PublicKey;
        SessionCipher cipher;
        try
        {
            cipher = SessionCrypto.Establish(E2ERole.Viewer, own, _sessionId, agentKey, ownKey);
        }
        catch (CryptographicException ex)
        {
            _log.KeyExchangeFailed(ex);
            _lastError = ViewerErrors.KeyExchangeFailed;
            _events.OnError(ViewerErrors.KeyExchangeFailed);
            return;
        }

        await ReplaceCipherAsync(cipher, cancellationToken).ConfigureAwait(false);
        _log.KeysEstablished();
        _events.OnReady(SessionCrypto.ComputeSecurityCode(_sessionId, agentKey, ownKey));
    }

    private void OnSessionData(SessionData data)
    {
        // Decryption runs only on this loop, and the cipher is replaced only from here: no lock needed to use it.
        if (Volatile.Read(ref _cipher) is not { } cipher)
        {
            return;
        }

        var plaintext = cipher.Decrypt(data.Channel, data.Sequence, data.Ciphertext.Span);
        if (plaintext is null)
        {
            return; // forged, replayed or reordered
        }

        SessionPayload payload;
        try
        {
            payload = SessionPayload.Parser.ParseFrom(plaintext);
        }
        catch (InvalidProtocolBufferException)
        {
            return;
        }

        if (PayloadChannels.Matches(data.Channel, payload))
        {
            _events.OnPayload(payload);
        }
    }

    // ------------------------------------------------------------------ keys

    private async Task ReplaceCipherAsync(SessionCipher? cipher, CancellationToken cancellationToken)
    {
        await _sendLock.WaitAsync(cancellationToken).ConfigureAwait(false);
        SessionCipher? previous;
        try
        {
            previous = Interlocked.Exchange(ref _cipher, cipher);
        }
        finally
        {
            _sendLock.Release();
        }

        previous?.Dispose();
    }

    /// <summary>Forgets all keys (end of the loop or disposal).</summary>
    private async Task CloseSessionPlaneAsync()
    {
        try
        {
            await ReplaceCipherAsync(null, CancellationToken.None).ConfigureAwait(false);
        }
        catch (ObjectDisposedException)
        {
            // already disposed
        }

        Interlocked.Exchange(ref _keyPair, null)?.Dispose();
    }
}
