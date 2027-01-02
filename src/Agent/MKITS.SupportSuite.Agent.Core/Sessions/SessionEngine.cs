// SPDX-License-Identifier: AGPL-3.0-only
// Copyright (C) MK-ITSolutions and contributors

using System.Collections.Concurrent;
using Google.Protobuf;
using MKITS.SupportSuite.Common.Timing;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using MKITS.SupportSuite.Agent.Core.Features;
using MKITS.SupportSuite.Agent.Core.Logging;
using MKITS.SupportSuite.Agent.Core.Recording;
using MKITS.SupportSuite.Common.Crypto;
using MKITS.SupportSuite.Common.Protocol;
using MKITS.SupportSuite.Common.Protocol.V0;
using MKITS.SupportSuite.Common.Transport;

namespace MKITS.SupportSuite.Agent.Core.Sessions;

/// <summary>
/// The session part shared by ad-hoc and permanent agents: viewers, consent dialog, end-to-end key exchange per
/// viewer, decrypting and dispatching session-plane payloads to the channel handlers, and the viewers' permissions
/// (checked here as well as on the relay). The owner runs the connection and feeds the frames in.
/// </summary>
internal sealed class SessionEngine : ISessionContext, IDisposable
{
    private readonly IAgentUserInterface _ui;
    private readonly ChannelHandlers _handlers;
    private readonly string _serverHost;
    private readonly Func<byte[], byte[]>? _signEphemeralKey;
    private readonly Func<CancellationToken, EncodedFrame?>? _recordingStills;
    private readonly TimeProvider _timeProvider;
    private readonly ILogger _log;
    private readonly ConcurrentDictionary<string, ViewerState> _viewers = new(StringComparer.Ordinal);
    private readonly bool _requireConsent;

    private const int MaxPreviousIds = 20;

    /// <summary>
    /// How long the consent stays valid for a viewer that left: the server lets a supporter come back for at most five
    /// minutes after a lost connection, and this is a little longer.
    /// </summary>
    internal static readonly TimeSpan DepartedConsentPeriod = TimeSpan.FromMinutes(10);

    /// <summary>
    /// Viewers the customer allowed in this session's consent dialog; kept across reconnects of the same session (the
    /// server re-announces allowed viewers without asking again).
    /// </summary>
    private readonly ConcurrentDictionary<string, Consent> _consented = new(StringComparer.Ordinal);

    /// <summary>Allowed viewers that left; one that comes back (<c>previous_viewer_ids</c>) is not asked about again.</summary>
    private readonly ConcurrentDictionary<string, Consent> _departed = new(StringComparer.Ordinal);

    // Open consent questions per viewer: closed when that viewer leaves (or asks again), so no stale dialog stays on
    // the customer's screen – an answer to it would mean nothing, and while it is open supporters' input is paused.
    private readonly ConcurrentDictionary<string, CancellationTokenSource> _consentQuestions = new(StringComparer.Ordinal);
    private FrameSocket? _socket;
    private string? _sessionId;
    private string _operatorName = string.Empty;
    private SessionRecorder? _recorder;

    /// <summary>
    /// Permanent devices pass <c>signEphemeralKey</c> to sign their ephemeral key with the device key (docs/protocol.md
    /// §6.5); <c>recordingStills</c> captures screen stills when the session is recorded (ADR-0031).
    /// <c>requireConsent</c> (ad-hoc sessions, which always ask – ADR-0014) answers a key exchange only for viewers the
    /// customer allowed in this agent's own consent dialog, so a rogue server cannot add a viewer without the question;
    /// permanent devices follow their group's policy, which only the server knows.
    /// </summary>
    public SessionEngine(
        IAgentUserInterface ui, IReadOnlyList<ISessionChannelHandler> handlers, string serverHost, Func<byte[], byte[]>? signEphemeralKey = null,
        ILogger? logger = null, Func<CancellationToken, EncodedFrame?>? recordingStills = null, TimeProvider? timeProvider = null,
        bool requireConsent = false)
    {
        _requireConsent = requireConsent;
        _recordingStills = recordingStills;
        _timeProvider = timeProvider ?? TimeProvider.System;
        _log = logger ?? NullLogger.Instance;
        _ui = ui;
        _handlers = new ChannelHandlers(handlers, _log);
        _serverHost = serverHost;
        _signEphemeralKey = signEphemeralKey;
    }

    public string? SessionId => _sessionId;

    public string OperatorName => _operatorName;

    /// <inheritdoc />
    public IReadOnlyCollection<string> ReadyViewerIds => _viewers.Values.Where(v => v.Cipher is not null).Select(v => v.Id).ToList();

    /// <inheritdoc />
    public IReadOnlyCollection<string> ReadyViewerIdsWith(ViewerPermissions required) =>
        _viewers.Values.Where(v => v.Cipher is not null && v.Permissions.HasFlag(required)).Select(v => v.Id).ToList();

    /// <inheritdoc />
    public ViewerPermissions PermissionsOf(string viewerId) =>
        _viewers.TryGetValue(viewerId, out var viewer) ? viewer.Permissions : ViewerPermissions.None;

    /// <inheritdoc />
    public string? DisplayNameOf(string viewerId) => _viewers.TryGetValue(viewerId, out var viewer) ? viewer.DisplayName : null;

    /// <summary>The connection frames are sent on (replaced after a reconnect).</summary>
    public void Attach(FrameSocket socket) => _socket = socket;

    /// <summary>
    /// Handles a session frame. Returns <c>true</c> if the frame was one of the session frames; <c>onEnded</c> is
    /// called with the end reason when the server ended the session.
    /// </summary>
    public async Task<bool> HandleAsync(Frame frame, CancellationToken cancellationToken, Action<string>? onEnded = null)
    {
        switch (frame.BodyCase)
        {
            case Frame.BodyOneofCase.SessionAssigned:
                if (_sessionId != frame.SessionAssigned.SessionId)
                {
                    ResetViewers();
                    ForgetConsent();
                    _log.SessionAssigned(frame.SessionAssigned.SessionId, frame.SessionAssigned.OperatorName);
                }

                _sessionId = frame.SessionAssigned.SessionId;
                _operatorName = frame.SessionAssigned.OperatorName;
                StartRecording(frame.SessionAssigned);
                _ui.OnSessionAssigned(_operatorName, frame.SessionAssigned.ConsentPolicy);
                _ui.OnStatusChanged(AgentStatus.WaitingForSupporter, _operatorName);
                return true;
            case Frame.BodyOneofCase.SessionState:
                OnSessionState(frame.SessionState, onEnded);
                return true;
            case Frame.BodyOneofCase.ViewerJoined:
                var joined = frame.ViewerJoined;
                var permissions = ParsePermissions(joined.Permissions);
                _viewers[joined.ViewerId] = new ViewerState(joined.ViewerId, joined.DisplayName, permissions);
                CarryConsentOver(joined, permissions);
                _recorder?.RecordEvent("viewer_joined", joined.DisplayName);
                if (_log.IsEnabled(LogLevel.Information))
                {
                    _log.ViewerJoined(joined.DisplayName, string.Join(", ", ChannelPermissions.ToNames(permissions)));
                }
                PublishSupporters();
                return true;
            case Frame.BodyOneofCase.ViewerLeft:
                if (_consented.TryRemove(frame.ViewerLeft.ViewerId, out var consent))
                {
                    consent.LastSeen = _timeProvider.GetSteadyTime();
                    _departed[frame.ViewerLeft.ViewerId] = consent;
                }

                CloseConsentQuestion(frame.ViewerLeft.ViewerId);
                if (_viewers.TryRemove(frame.ViewerLeft.ViewerId, out var left))
                {
                    _log.ViewerLeft(left.DisplayName);
                    _recorder?.RecordEvent("viewer_left", left.DisplayName);
                    _handlers.ViewerGone(left.Id);
                    left.Dispose();
                }

                PublishSupporters();
                return true;
            case Frame.BodyOneofCase.ConsentRequest:
                // Do not block the receive loop while the dialog is open.
                _ = AskConsentAsync(frame.ConsentRequest, cancellationToken);
                return true;
            case Frame.BodyOneofCase.KeyExchange:
                await OnKeyExchangeAsync(frame.KeyExchange, cancellationToken).ConfigureAwait(false);
                return true;
            case Frame.BodyOneofCase.SessionData:
                await OnSessionDataAsync(frame.SessionData, cancellationToken).ConfigureAwait(false);
                return true;
            default:
                return false;
        }
    }

    /// <summary>The session is over (ended or left): forget the session and all viewers.</summary>
    public void EndSession()
    {
        ResetViewers();
        ForgetConsent();
        _handlers.Reset();
        _sessionId = null;
        _operatorName = string.Empty;
        StopRecording();
    }

    /// <inheritdoc />
    public async Task SendAsync(string? viewerId, SessionPayload payload, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(payload);

        var socket = _socket;
        var sessionId = _sessionId;
        if (socket is null || sessionId is null)
        {
            return;
        }

        _recorder?.RecordOutgoing(payload);
        var channel = (uint)PayloadChannels.For(payload);
        var required = ChannelPermissions.Required(channel);
        var plaintext = payload.ToByteArray();
        if (plaintext.Length > FrameCodec.MaxPayloadSize)
        {
            // The relay would close this connection (and with it the session for every viewer): drop the payload.
            _log.PayloadTooLarge(payload.BodyCase.ToString(), plaintext.Length);
            return;
        }

        var targets = viewerId is null
            ? _viewers.Values.Where(v => v.Cipher is not null && v.Permissions.HasFlag(required)).ToList()
            : _viewers.TryGetValue(viewerId, out var one) && one.Cipher is not null && one.Permissions.HasFlag(required) ? [one] : [];

        foreach (var viewer in targets)
        {
            // Encrypt and send under the viewer's lock: sequence numbers must reach the wire in order.
            await viewer.SendLock.WaitAsync(cancellationToken).ConfigureAwait(false);
            try
            {
                // A viewer reset meanwhile (connection loss, re-keying) has no cipher any more: nothing to send to it.
                if (viewer.Cipher is not { } cipher)
                {
                    continue;
                }

                var (sequence, ciphertext) = cipher.Encrypt(channel, plaintext);
                await socket.SendAsync(new Frame
                {
                    SessionData = new SessionData
                    {
                        SessionId = sessionId,
                        ViewerId = viewer.Id,
                        Channel = channel,
                        Sequence = sequence,
                        Ciphertext = ByteString.CopyFrom(ciphertext),
                    },
                }, cancellationToken).ConfigureAwait(false);
            }
            catch (Exception ex) when (ex is System.Net.WebSockets.WebSocketException or IOException or ObjectDisposedException)
            {
                // The connection just broke (or the viewer's keys were reset while it was encrypted). The receive loop
                // notices the loss and resumes; the viewers' keys are reset then, and transfers stop. Throwing here reached
                // the customer's buttons ("Send file", chat, the clipboard timer) as an unhandled exception and crashed the
                // client window.
                _log.SendOnLostConnection(payload.BodyCase);
                return;
            }
            finally
            {
                viewer.SendLock.Release();
            }
        }
    }

    /// <summary>Keys are bound to a connection: after a connection loss the server announces the viewers again.</summary>
    public void ResetViewers()
    {
        foreach (var viewerId in _consentQuestions.Keys.ToList())
        {
            CloseConsentQuestion(viewerId);
        }

        foreach (var viewer in _viewers.Values)
        {
            if (_consented.TryGetValue(viewer.Id, out var consent))
            {
                consent.LastSeen = _timeProvider.GetSteadyTime();
            }

            _handlers.ViewerGone(viewer.Id);
            viewer.Dispose();
        }

        _viewers.Clear();
        PublishSupporters();
    }

    /// <summary>
    /// Servers before protocol 0.3 do not send permissions; their sessions are ad-hoc with full rights. The relay
    /// enforces the permissions anyway – this is defense in depth.
    /// </summary>
    private static ViewerPermissions ParsePermissions(Google.Protobuf.Collections.RepeatedField<string> names) =>
        names.Count == 0 ? ViewerPermissions.All : ChannelPermissions.Parse(names);

    private void OnSessionState(SessionState state, Action<string>? onEnded)
    {
        switch (state.Status)
        {
            case SessionStatus.WaitingForViewer:
                _ui.OnStatusChanged(AgentStatus.WaitingForSupporter, _operatorName);
                break;
            case SessionStatus.AwaitingConsent:
                _ui.OnStatusChanged(AgentStatus.AwaitingConsent, null);
                break;
            case SessionStatus.Active:
                _ui.OnStatusChanged(AgentStatus.Active, null);
                break;
            case SessionStatus.Ended:
                _log.SessionEnded(_sessionId, string.IsNullOrEmpty(state.EndReason) ? "ended" : state.EndReason);
                onEnded?.Invoke(string.IsNullOrEmpty(state.EndReason) ? "ended" : state.EndReason);
                break;
            default:
                break;
        }
    }

    private async Task AskConsentAsync(ConsentRequest request, CancellationToken cancellationToken)
    {
        using var asking = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        CloseConsentQuestion(request.ViewerId); // asked again (e.g. after a resume): one dialog per viewer
        _consentQuestions[request.ViewerId] = asking;
        bool granted;
        try
        {
            using var question = CustomerQuestions.Open(); // no supporter input while the customer decides
            granted = await _ui.RequestConsentAsync(
                new ConsentPrompt(_serverHost, _operatorName, request.SupporterDisplayName, request.RequestedPermissions.ToList(), _recorder is not null),
                asking.Token).ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (asking.IsCancellationRequested)
        {
            return; // closed on purpose (viewer left, session over): nobody waits for an answer
        }
        catch (Exception ex)
        {
            // The question could not be shown (the window or the user-session process failed). Without an answer the
            // supporter would wait for the server's consent timeout and then read "the customer did not answer":
            // decline at once instead – no access without a "yes".
            _log.ConsentFailed(request.SupporterDisplayName, ex);
            granted = false;
        }
        finally
        {
            _consentQuestions.TryRemove(KeyValuePair.Create(request.ViewerId, asking));
        }

        if (asking.IsCancellationRequested)
        {
            return; // closed because the viewer left (the dialog reports that as "deny"): nobody waits for an answer
        }

        _log.ConsentAnswered(request.SupporterDisplayName, granted ? "granted" : "declined");
        if (granted)
        {
            _consented[request.ViewerId] = new Consent(request.SupporterDisplayName, ParsePermissions(request.RequestedPermissions)); // before the answer: the viewer's key exchange follows it
        }
        else
        {
            _consented.TryRemove(request.ViewerId, out _); // the latest answer counts, also after an earlier "allow"
        }
        if (_socket is { } socket)
        {
            try
            {
                await socket.SendAsync(new Frame
                {
                    ConsentResponse = new ConsentResponse { SessionId = request.SessionId, ViewerId = request.ViewerId, Granted = granted },
                }, cancellationToken).ConfigureAwait(false);
            }
            catch (Exception ex) when (ex is System.Net.WebSockets.WebSocketException or IOException or OperationCanceledException or ObjectDisposedException)
            {
                // connection lost; the server asks again after a resume
            }
        }
    }

    /// <summary>
    /// The same supporter after a lost connection: the customer's answer still holds, for the name and the permissions
    /// that were shown. Each earlier id counts once.
    /// </summary>
    private void CarryConsentOver(ViewerJoined joined, ViewerPermissions permissions)
    {
        foreach (var previous in joined.PreviousViewerIds.Take(MaxPreviousIds))
        {
            // Still in _consented: this agent was away as well and did not hear that the viewer left.
            if ((_departed.TryRemove(previous, out var consent) || _consented.TryRemove(previous, out consent))
                && _timeProvider.GetSteadyTime() - consent.LastSeen <= DepartedConsentPeriod
                && consent.DisplayName == joined.DisplayName && (permissions & ~consent.Permissions) == ViewerPermissions.None)
            {
                _consented[joined.ViewerId] = new Consent(consent.DisplayName, consent.Permissions);
            }
        }
    }

    private void ForgetConsent()
    {
        _consented.Clear();
        _departed.Clear();
    }

    private void CloseConsentQuestion(string viewerId)
    {
        if (_consentQuestions.TryRemove(viewerId, out var asking))
        {
            try
            {
                asking.Cancel();
            }
            catch (ObjectDisposedException)
            {
                // answered just now
            }
        }
    }

    /// <summary>The viewer starts the key exchange; the agent answers with its own ephemeral key.</summary>
    private async Task OnKeyExchangeAsync(KeyExchange exchange, CancellationToken cancellationToken)
    {
        if (_sessionId is not { } sessionId || _socket is not { } socket || !_viewers.TryGetValue(exchange.ViewerId, out var viewer))
        {
            return;
        }

        if (_requireConsent && !_consented.ContainsKey(exchange.ViewerId))
        {
            _log.KeyExchangeWithoutConsent(viewer.DisplayName);
            return; // never allowed by the customer: no keys, so no screen and no input
        }

        using var own = new E2EKeyPair();
        var viewerKey = exchange.EphemeralPublicKey.ToByteArray();
        SessionCipher cipher;
        try
        {
            cipher = SessionCrypto.Establish(E2ERole.Agent, own, sessionId, own.PublicKey, viewerKey);
        }
        catch (System.Security.Cryptography.CryptographicException)
        {
            _log.KeyExchangeFailed(viewer.DisplayName);
            return; // invalid key from the viewer – no session plane for it
        }

        viewer.ReplaceCipher(cipher);
        var answer = new KeyExchange { SessionId = sessionId, ViewerId = viewer.Id, EphemeralPublicKey = ByteString.CopyFrom(own.PublicKey) };
        if (_signEphemeralKey is { } sign)
        {
            answer.DeviceSignature = ByteString.CopyFrom(sign(own.PublicKey));
        }

        await socket.SendAsync(new Frame { KeyExchange = answer }, cancellationToken).ConfigureAwait(false);

        _ui.OnSecurityCode(viewer.DisplayName, SessionCrypto.ComputeSecurityCode(sessionId, own.PublicKey, viewerKey));
        _log.ViewerReady(viewer.DisplayName);

        await _handlers.ViewerReadyAsync(this, viewer.Id, cancellationToken).ConfigureAwait(false);
    }

    private async Task OnSessionDataAsync(SessionData data, CancellationToken cancellationToken)
    {
        if (!_viewers.TryGetValue(data.ViewerId, out var viewer) || viewer.Cipher is not { } cipher)
        {
            return;
        }

        if (!viewer.Permissions.HasFlag(ChannelPermissions.Required(data.Channel)))
        {
            _log.PayloadDropped(viewer.DisplayName, data.Channel, "no permission");
            return;
        }

        var plaintext = cipher.Decrypt(data.Channel, data.Sequence, data.Ciphertext.Span);
        if (plaintext is null)
        {
            _log.PayloadDropped(viewer.DisplayName, data.Channel, "not decryptable (forged, replayed or old key)");
            return;
        }

        SessionPayload payload;
        try
        {
            payload = SessionPayload.Parser.ParseFrom(plaintext);
        }
        catch (InvalidProtocolBufferException)
        {
            _log.PayloadDropped(viewer.DisplayName, data.Channel, "malformed");
            return;
        }

        if (!PayloadChannels.Matches(data.Channel, payload))
        {
            _log.PayloadDropped(viewer.DisplayName, data.Channel, "payload does not belong to the channel");
            return;
        }

        _recorder?.RecordIncoming(viewer.DisplayName, payload);
        if (payload.BodyCase == SessionPayload.BodyOneofCase.ChatMessage)
        {
            await PassChatOnAsync(viewer, payload.ChatMessage.Text, cancellationToken).ConfigureAwait(false);
        }

        await _handlers.PayloadAsync(this, viewer.Id, payload, cancellationToken).ConfigureAwait(false);
    }

    /// <summary>
    /// Shows a supporter's message to the other supporters too: they saw only the customer's answers. Done here, not by
    /// the chat handler – that one may run in the user's process, which must not speak for a supporter, or not run at
    /// all (nobody logged on). The relay cannot do it, it has no key.
    /// </summary>
    private async Task PassChatOnAsync(ViewerState author, string text, CancellationToken cancellationToken)
    {
        if (string.IsNullOrWhiteSpace(text))
        {
            return;
        }

        var message = new SessionPayload
        {
            ChatMessage = new ChatMessage
            {
                Author = Truncate(author.DisplayName, ChatHandler.MaxAuthorLength),
                Text = Truncate(text, ChatHandler.MaxTextLength),
                TimestampMs = (ulong)_timeProvider.GetUtcNow().ToUnixTimeMilliseconds(),
                FromSupporter = true,
            },
        };
        foreach (var other in _viewers.Values.Where(v => v != author).ToList())
        {
            await SendAsync(other.Id, message, cancellationToken).ConfigureAwait(false);
        }

        static string Truncate(string value, int maxLength) => value.Length <= maxLength ? value : value[..maxLength];
    }

    /// <summary>
    /// Starts the recorder once per session when the server says it is recorded (ADR-0031). Without a usable key the
    /// session goes on unrecorded – the server only assigns recorded sessions to agents that announced recording.
    /// </summary>
    private void StartRecording(SessionAssigned assigned)
    {
        if (_recorder is not null || !assigned.Recording || assigned.RecordingKey is not { } key)
        {
            _ui.OnRecordingChanged(_recorder is not null);
            return;
        }

        try
        {
            _recorder = new SessionRecorder(
                assigned.SessionId, key,
                (frame, token) => _socket is { } socket ? socket.SendAsync(frame, token) : throw new InvalidOperationException("Not connected."),
                _recordingStills, _timeProvider);
            _recorder.StartStills();
            _log.RecordingStarted(assigned.RecordingKey.KeyId);
        }
        catch (System.Security.Cryptography.CryptographicException)
        {
            _log.RecordingKeyInvalid();
        }

        _ui.OnRecordingChanged(_recorder is not null);
    }

    /// <summary>Stops a running recording (its last chunks are sent in the background).</summary>
    public void Dispose() => StopRecording();

    private void StopRecording()
    {
        if (Interlocked.Exchange(ref _recorder, null) is { } recorder)
        {
            _ = recorder.DisposeAsync().AsTask();
            _ui.OnRecordingChanged(false);
        }
    }

    private void PublishSupporters() => _ui.OnSupportersChanged(_viewers.Values.Select(v => v.DisplayName).ToList());

    /// <summary>What the customer said yes to.</summary>
    private sealed class Consent(string displayName, ViewerPermissions permissions)
    {
        public string DisplayName { get; } = displayName;

        public ViewerPermissions Permissions { get; } = permissions;

        /// <summary>When the viewer left or this agent lost its connection; meaningless while the viewer is there.</summary>
        public DateTimeOffset LastSeen { get; set; } = DateTimeOffset.MinValue;
    }

    /// <summary>One connected supporter, its permissions and its end-to-end cipher.</summary>
    private sealed class ViewerState(string id, string displayName, ViewerPermissions permissions) : IDisposable
    {
        private SessionCipher? _cipher;

        public string Id { get; } = id;

        public string DisplayName { get; } = displayName;

        public ViewerPermissions Permissions { get; } = permissions;

        public SemaphoreSlim SendLock { get; } = new(1, 1);

        public SessionCipher? Cipher => Volatile.Read(ref _cipher);

        public void ReplaceCipher(SessionCipher cipher) => Interlocked.Exchange(ref _cipher, cipher)?.Dispose();

        /// <summary>
        /// Drops the keys. <see cref="SendLock"/> is deliberately not disposed: a send may still wait on it or hold it
        /// (the viewer is reset when the connection breaks, often in the middle of a send). Disposing it made the holder's
        /// release throw and left the waiter hanging forever – a "Send file" that never returned. Without a wait handle
        /// a semaphore holds nothing that needs disposing.
        /// </summary>
        public void Dispose() => Interlocked.Exchange(ref _cipher, null)?.Dispose();
    }
}
