// SPDX-License-Identifier: AGPL-3.0-only
// Copyright (C) MK-ITSolutions and contributors

using System.Collections.Concurrent;
using Google.Protobuf;
using MKITS.SupportSuite.Agent.Core.Features;
using MKITS.SupportSuite.Agent.Core.Sessions;
using MKITS.SupportSuite.Common.Protocol;
using MKITS.SupportSuite.Common.Protocol.V0;

namespace MKITS.SupportSuite.Agent.Core.Bridge;

/// <summary>A connection to the agent's process in the logged-on user's session. Disposing ends that process.</summary>
public interface IUserSessionConnection : IAsyncDisposable
{
    Stream Stream { get; }

    /// <summary>
    /// <c>false</c> once another session is the active one at the console or seat (fast user switching): the window
    /// then shows nothing to whoever sits there now. <c>true</c> while that cannot be told (a switch in progress).
    /// </summary>
    bool IsCurrent => true;
}

/// <summary>Starts the user-session process and connects to it (platform-specific).</summary>
public interface IUserSessionConnector
{
    /// <summary>Returns <c>null</c> when nobody is logged on or the process could not be started.</summary>
    Task<IUserSessionConnection?> ConnectAsync(CancellationToken cancellationToken);
}

/// <summary>
/// Service side of the split agent (Windows service / Linux system service): forwards the channels that need the
/// logged-on user – chat, clipboard, files, shell – to a process in the user's session, which runs the normal channel
/// handlers with the <b>user's</b> rights, and lets that process show the consent dialog and the session window.
/// The connection, the device key and the end-to-end keys stay in the service. Without a user session (nobody logged
/// on) these channels are not available and the <c>fallback</c> UI handles consent and notices.
/// <para>
/// <c>forwardedChannels</c> narrows the forwarded channels (the Linux service runs the shell itself); it can only pick
/// from the user channels. Screen and input stay in the service – unless <c>desktopInUserSession</c> says that only
/// the user's session can reach the desktop (Wayland: the portal belongs to the user's session); then video, display
/// and input are forwarded too (<see cref="ForwardsDesktop"/>), and the recording's screen stills are asked from there
/// as well (<see cref="CaptureStill"/>). That is decided again whenever a session window connects and while there is
/// none – a user who logs on to Wayland during a session, or a switch between X11 and Wayland users – and announced
/// through <see cref="DesktopForwardingChanged"/>.
/// </para>
/// <para>
/// While a session runs without a session window (nobody logged on yet, or the user logged off), the bridge tries again
/// every <c>userRetryInterval</c> (default 10 s): a user who logs on during the session gets the window – with the
/// banner of who is connected – and chat, clipboard and files work from then on. At the same interval it checks that
/// the window still runs in the active session; after a user switch it moves to the new user's session. A window that
/// does not read for <c>writeTimeout</c> (default <see cref="WriteTimeout"/>) hangs and is replaced in the same way.
/// </para>
/// <para>
/// A chat message waits for a window that is still starting; without one its author is told that nobody there saw it
/// (<c>ChatNotShown</c>).
/// </para>
/// </summary>
public sealed class UserSessionBridge(
    IUserSessionConnector connector, IAgentUserInterface fallback, IReadOnlyCollection<Channel>? forwardedChannels = null, Func<bool>? desktopInUserSession = null,
    TimeSpan? userRetryInterval = null, TimeSpan? writeTimeout = null)
    : ISessionChannelHandler, IAgentUserInterface, IRecordingStillSource, IAsyncDisposable
{
    /// <summary>How long a consent request waits for the user-session process to come up.</summary>
    internal static readonly TimeSpan StartTimeout = TimeSpan.FromSeconds(20);

    /// <summary>How long a recording still may take in the user's session; a later answer is ignored.</summary>
    internal static readonly TimeSpan StillTimeout = TimeSpan.FromSeconds(2);

    /// <summary>How long the window's process may leave a message unread before it counts as hanging.</summary>
    internal static readonly TimeSpan WriteTimeout = TimeSpan.FromSeconds(10);

    /// <summary><c>FileCancel.reason</c> for an offer that nobody can be asked about.</summary>
    internal const string NoUserReason = "no_user";

    /// <summary>Chat messages that wait for the window to start; further ones count as not shown.</summary>
    internal const int MaxWaitingChat = 50;

    private static readonly HashSet<Channel> UserChannels = [Channel.Chat, Channel.Clipboard, Channel.File, Channel.Shell];
    private static readonly HashSet<Channel> DesktopChannels = [Channel.Video, Channel.Display, Channel.Input];

    private readonly HashSet<Channel> _forwarded = forwardedChannels is null
        ? UserChannels
        : forwardedChannels.All(UserChannels.Contains)
            ? [.. forwardedChannels]
            : throw new ArgumentException("Only chat, clipboard, file and shell can be forwarded to the user's session.", nameof(forwardedChannels));

    private readonly SemaphoreSlim _writeLock = new(1, 1);
    private readonly Lock _gate = new();
    private readonly ConcurrentDictionary<int, TaskCompletionSource<bool>> _consents = new();
    private readonly ConcurrentDictionary<int, TaskCompletionSource<EncodedFrame?>> _stills = new();
    private readonly CancellationTokenSource _disposed = new();
    private readonly SessionWindowWork _work = new();

    /// <summary>Each viewer's last view settings: a window that takes over the screen late shows what was asked.</summary>
    private readonly ViewSettings _viewSettings = new();
    private readonly TimeSpan _writeTimeout = writeTimeout ?? WriteTimeout;
    private readonly TimeSpan _retryInterval = userRetryInterval ?? TimeSpan.FromSeconds(10);

    /// <summary>Incremented when a session starts or ends; a retry loop of an older session stops.</summary>
    private int _session;
    private Task<IUserSessionConnection?>? _starting;
    private IUserSessionConnection? _connection;
    private ISessionContext? _context;
    private int _nextConsentId;
    private int _nextStillId;
    private volatile bool _forwardsDesktop;

    /// <summary>Incremented whenever the connection is stopped; a connect attempt of an older generation is discarded.</summary>
    private int _generation;

    /// <summary>
    /// The viewers that <see cref="OnViewerReadyAsync"/> was called for, under <see cref="_gate"/>. Whoever is in here when
    /// a window connects is announced to it then; all others announce themselves. Without this, a supporter who came at
    /// that very moment was announced twice, and on Wayland the second time reset the monitor and quality they chose.
    /// </summary>
    private readonly HashSet<string> _readyViewers = new(StringComparer.Ordinal);

    /// <summary>Viewers that know that nobody sees their chat messages – told once until a window comes up. Under <see cref="_gate"/>.</summary>
    private readonly HashSet<string> _toldNotShown = new(StringComparer.Ordinal);

    // Chat messages reach the window one after the other, also those that waited for it. Under _gate.
    private Task _chatTurn = Task.CompletedTask;
    private int _waitingChat;

    // Last known state, sent to a user-session process that connects late.
    private (string Operator, ConsentPolicy Policy)? _assigned;
    private (AgentStatus Status, string? Detail)? _status;
    private IReadOnlyList<string> _supporters = [];
    private volatile bool _recording;

    /// <summary>The user clicked "End session" in the session window.</summary>
    public event EventHandler? EndSessionRequested;

    /// <summary>Whether a user-session process is connected right now.</summary>
    public bool IsConnected => Volatile.Read(ref _connection) is not null;

    /// <summary>
    /// The current session's screen and input are handled in the user's session (decided again when a session window
    /// connects, see <see cref="DesktopForwardingChanged"/>); the service's own screen and input handlers stay idle then
    /// (see <see cref="Features.SwitchableHandler"/>).
    /// </summary>
    public bool ForwardsDesktop => _forwardsDesktop;

    /// <summary><see cref="ForwardsDesktop"/> changed: the service's own screen and input must start or stop.</summary>
    public event EventHandler? DesktopForwardingChanged;

    private void UpdateDesktopForwarding()
    {
        var forwards = desktopInUserSession?.Invoke() ?? false;
        if (forwards != _forwardsDesktop)
        {
            _forwardsDesktop = forwards;
            DesktopForwardingChanged?.Invoke(this, EventArgs.Empty);
        }
    }

    // ------------------------------------------------------------------ IAgentUserInterface (called by the session engine)

    public void OnSessionAssigned(string operatorName, ConsentPolicy policy)
    {
        fallback.OnSessionAssigned(operatorName, policy);
        UpdateDesktopForwarding();
        _assigned = (operatorName, policy);
        _status = null;
        _supporters = [];
        _ = StartAsync(); // the window (if any) and the user-rights handlers come up while the supporter connects
        _ = SendAsync(AssignedMessage(operatorName, policy));
        _ = RetryWhileNobodyIsThereAsync(Interlocked.Increment(ref _session));
    }

    public void OnStatusChanged(AgentStatus status, string? detail)
    {
        fallback.OnStatusChanged(status, detail);
        if (status is AgentStatus.Idle or AgentStatus.Reconnecting or AgentStatus.Ended)
        {
            Interlocked.Increment(ref _session); // no more retries for this session
            _ = StopAsync(); // no session: no process in the user's session
            return;
        }

        _status = (status, detail);
        _ = SendAsync(StatusMessage(status, detail));
    }

    public void OnSupportersChanged(IReadOnlyList<string> displayNames)
    {
        ArgumentNullException.ThrowIfNull(displayNames);
        if (!IsConnected)
        {
            fallback.OnSupportersChanged(displayNames); // e.g. the "notify" message box
        }

        _supporters = displayNames.ToList();
        _ = SendAsync(SupportersMessage(_supporters));
    }

    /// <summary>
    /// The recording banner belongs to the window in the user's session (ADR-0031): without this the customer saw no
    /// sign of a recorded session whenever someone was logged on.
    /// </summary>
    public void OnRecordingChanged(bool recording)
    {
        fallback.OnRecordingChanged(recording);
        _recording = recording;
        _ = SendAsync(RecordingMessage(recording));
    }

    public void OnSecurityCode(string supporterDisplayName, string securityCode)
    {
        fallback.OnSecurityCode(supporterDisplayName, securityCode);
        _ = SendAsync(BridgeProtocol.Build(BridgeMessageType.SecurityCode, w =>
        {
            w.Write(supporterDisplayName);
            w.Write(securityCode);
        }));
    }

    public async Task<bool> RequestConsentAsync(ConsentPrompt prompt, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(prompt);

        var connection = await WaitForConnectionAsync(cancellationToken).ConfigureAwait(false);
        if (connection is null)
        {
            return await fallback.RequestConsentAsync(prompt, cancellationToken).ConfigureAwait(false);
        }

        var id = Interlocked.Increment(ref _nextConsentId);
        var answer = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
        _consents[id] = answer;
        try
        {
            var asked = await TrySendAsync(BridgeProtocol.Build(BridgeMessageType.ConsentRequest, w =>
            {
                w.Write(id);
                w.Write(prompt.ServerHost);
                w.Write(prompt.OperatorName);
                w.Write(prompt.SupporterDisplayName);
                BridgeProtocol.WriteStrings(w, prompt.Permissions);
                w.Write(prompt.Recording); // announced before the customer agrees (ADR-0031)
            })).ConfigureAwait(false);
            if (!asked)
            {
                return false; // the window went away just now: nobody was asked, so the answer is "no" – at once
            }

            return await answer.Task.WaitAsync(cancellationToken).ConfigureAwait(false);
        }
        catch (OperationCanceledException)
        {
            // Nobody waits for the answer any more (the viewer left): close the dialog in the user's session too.
            _ = SendAsync(BridgeProtocol.Build(BridgeMessageType.ConsentCancel, w => w.Write(id)));
            throw;
        }
        finally
        {
            _consents.TryRemove(id, out _);
        }
    }

    /// <summary>
    /// A still for the recording (ADR-0031) while the desktop is handled in the user's session (Wayland: only that
    /// session's portal can capture); <c>null</c> otherwise, or when no plausible JPEG arrives within
    /// <see cref="StillTimeout"/>. Called by the recorder's still loop on the thread pool, so it may wait.
    /// </summary>
    public EncodedFrame? CaptureStill(CancellationToken cancellationToken)
    {
        if (!_forwardsDesktop || !IsConnected)
        {
            return null;
        }

        var id = Interlocked.Increment(ref _nextStillId);
        var answer = new TaskCompletionSource<EncodedFrame?>(TaskCreationOptions.RunContinuationsAsynchronously);
        _stills[id] = answer;
        try
        {
            SendAsync(BridgeProtocol.Build(BridgeMessageType.StillRequest, w => w.Write(id))).GetAwaiter().GetResult();
            return answer.Task.WaitAsync(StillTimeout, cancellationToken).GetAwaiter().GetResult();
        }
        catch (Exception ex) when (ex is TimeoutException or OperationCanceledException)
        {
            return null;
        }
        finally
        {
            _stills.TryRemove(id, out _);
        }
    }

    // ------------------------------------------------------------------ ISessionChannelHandler

    public async Task HandleAsync(ISessionContext context, string viewerId, SessionPayload payload, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(payload);
        ArgumentNullException.ThrowIfNull(context);
        _context = context;
        _viewSettings.Remember(viewerId, payload); // also while the service has the screen: needed when a window takes over

        if (!IsForwarded(PayloadChannels.For(payload)))
        {
            return;
        }

        var message = PayloadMessage(viewerId, payload);
        if (payload.BodyCase == SessionPayload.BodyOneofCase.ChatMessage)
        {
            var shown = ShowChatAsync(context, viewerId, message);
            if (IsConnected)
            {
                await shown.ConfigureAwait(false); // not faster than the window reads
            }

            return;
        }

        _work.Observe(viewerId, payload); // a request that is refused below is taken off again by its refusal
        if (payload.BodyCase is not (SessionPayload.BodyOneofCase.ShellOpen or SessionPayload.BodyOneofCase.FileOffer))
        {
            await SendAsync(message).ConfigureAwait(false); // dropped without a session window (nobody logged on)
            return;
        }

        // A request the supporter waits for: it must reach the session window, or be refused.
        if (IsConnected)
        {
            if (!await TrySendAsync(message).ConfigureAwait(false))
            {
                await RefuseAsync(context, viewerId, payload).ConfigureAwait(false); // the window went away just now
            }

            return;
        }

        _ = ForwardOnceStartedAsync(context, viewerId, payload, message); // in the background: it may still be starting
    }

    public Task OnViewerReadyAsync(ISessionContext context, string viewerId, CancellationToken cancellationToken)
    {
        _context = context;
        lock (_gate)
        {
            _readyViewers.Add(viewerId);
            if (_connection is null)
            {
                return Task.CompletedTask; // announced when a window connects
            }
        }

        return SendAsync(ViewerReadyMessage(viewerId, context.DisplayNameOf(viewerId)));
    }

    public void OnViewerGone(string viewerId)
    {
        lock (_gate)
        {
            _readyViewers.Remove(viewerId);
            _toldNotShown.Remove(viewerId);
        }

        _work.ViewerGone(viewerId);
        _viewSettings.Forget(viewerId);
        _ = SendAsync(BridgeProtocol.Build(BridgeMessageType.ViewerGone, w => w.Write(viewerId)));
    }

    private bool IsForwarded(Channel channel) => _forwarded.Contains(channel) || (_forwardsDesktop && DesktopChannels.Contains(channel));

    public async ValueTask DisposeAsync()
    {
        await _disposed.CancelAsync().ConfigureAwait(false);
        await StopAsync().ConfigureAwait(false);
        _disposed.Dispose();
        _writeLock.Dispose();
    }

    // ------------------------------------------------------------------ connection

    private Task<IUserSessionConnection?> StartAsync()
    {
        lock (_gate)
        {
            // An attempt that found nobody does not count: a connector may answer synchronously (the Linux one does
            // when nobody is logged on), so its own reset of _starting ran before the assignment below.
            if (_starting is { } attempt && !(attempt.IsCompletedSuccessfully && attempt.Result is null))
            {
                return attempt;
            }

            _starting = ConnectAndServeAsync(_generation);
            return _starting;
        }
    }

    private async Task<IUserSessionConnection?> ConnectAndServeAsync(int generation)
    {
        IUserSessionConnection? connection;
        try
        {
            connection = await connector.ConnectAsync(_disposed.Token).ConfigureAwait(false);
        }
        catch (Exception ex) when (ex is IOException or OperationCanceledException or UnauthorizedAccessException or InvalidOperationException)
        {
            connection = null;
        }

        if (connection is null)
        {
            lock (_gate)
            {
                if (generation == _generation)
                {
                    _starting = null; // try again with the next session
                }
            }

            return null;
        }

        bool current;
        List<string> waiting;
        lock (_gate)
        {
            // The session may have ended while the process was coming up: never resurrect a stopped connection.
            current = generation == _generation;
            if (current)
            {
                _connection = connection;
                _toldNotShown.Clear();
            }

            waiting = [.. _readyViewers];
        }

        if (!current)
        {
            await connection.DisposeAsync().ConfigureAwait(false);
            return null;
        }

        UpdateDesktopForwarding(); // the window's session decides: Wayland → screen and input go through it
        _ = ReadLoopAsync(connection);

        // Catch up: the session may have started while the process was coming up.
        if (_assigned is { } assigned)
        {
            await SendAsync(AssignedMessage(assigned.Operator, assigned.Policy)).ConfigureAwait(false);
        }

        if (_status is { } status)
        {
            await SendAsync(StatusMessage(status.Status, status.Detail)).ConfigureAwait(false);
        }

        await SendAsync(SupportersMessage(_supporters)).ConfigureAwait(false);
        await SendAsync(RecordingMessage(_recording)).ConfigureAwait(false);

        // Supporters who are already connected (the window came up late, or the user logged on during the session):
        // without this, its chat would not know their names and "send file" would have nobody to send to.
        if (_context is { } context)
        {
            foreach (var viewerId in waiting.Intersect(context.ReadyViewerIds))
            {
                await SendAsync(ViewerReadyMessage(viewerId, context.DisplayNameOf(viewerId))).ConfigureAwait(false);
                if (_forwardsDesktop)
                {
                    // The monitor, codec and frame rate the viewer asked for.
                    await _viewSettings.ReplayAsync(viewerId, payload => SendAsync(PayloadMessage(viewerId, payload))).ConfigureAwait(false);
                }
            }
        }

        return connection;
    }

    private static byte[] ViewerReadyMessage(string viewerId, string? displayName) => BridgeProtocol.Build(BridgeMessageType.ViewerReady, w =>
    {
        w.Write(viewerId);
        w.Write(displayName ?? string.Empty); // the chat shows this name, not the one a viewer claims
    });

    /// <summary>Starts the session window as soon as somebody is there, for as long as this session lasts.</summary>
    private async Task RetryWhileNobodyIsThereAsync(int session)
    {
        try
        {
            using var timer = new PeriodicTimer(_retryInterval);
            while (await timer.WaitForNextTickAsync(_disposed.Token).ConfigureAwait(false) && Volatile.Read(ref _session) == session)
            {
                if (Volatile.Read(ref _connection) is { IsCurrent: false } stale)
                {
                    // Another user is at the screen now: the old window (and what ran in it) goes, a new one comes up
                    // in the active session, so whoever sits there sees who is connected.
                    await LoseAsync(stale).ConfigureAwait(false);
                }

                if (!IsConnected)
                {
                    UpdateDesktopForwarding(); // e.g. back at an X11 login screen: the service shows it again
                    await StartAsync().ConfigureAwait(false);
                }
            }
        }
        catch (Exception ex) when (ex is OperationCanceledException or ObjectDisposedException)
        {
            // disposed
        }
    }

    private static byte[] PayloadMessage(string viewerId, SessionPayload payload) => BridgeProtocol.Build(BridgeMessageType.Payload, w =>
    {
        w.Write(viewerId);
        var bytes = payload.ToByteArray();
        w.Write(bytes.Length);
        w.Write(bytes);
    });

    /// <summary>
    /// Passes a chat message to the session window, once it is there and after the messages before it. Without a window
    /// the supporter is told: they used to wait for an answer to a message nobody had seen.
    /// </summary>
    private Task ShowChatAsync(ISessionContext context, string viewerId, byte[] message)
    {
        var session = Volatile.Read(ref _session);
        lock (_gate)
        {
            if (_waitingChat < MaxWaitingChat)
            {
                _waitingChat++;
                _chatTurn = ShowInTurnAsync(_chatTurn);
                return _chatTurn;
            }
        }

        return TellNotShownAsync(context, viewerId);

        async Task ShowInTurnAsync(Task previous)
        {
            await previous.ConfigureAwait(ConfigureAwaitOptions.ForceYielding); // leaves the lock; a turn never fails
            try
            {
                if (Volatile.Read(ref _session) != session)
                {
                    return; // the session ended meanwhile: no window for it, and nothing for the window of the next one
                }

                // Also while connected: the window must know who the supporter is before it shows the message.
                var connection = await WaitForConnectionAsync(_disposed.Token).ConfigureAwait(false);
                if (Volatile.Read(ref _session) != session)
                {
                    return;
                }

                if (connection is null || !await TrySendAsync(message).ConfigureAwait(false))
                {
                    await TellNotShownAsync(context, viewerId).ConfigureAwait(false);
                }
            }
            catch (Exception ex) when (ex is OperationCanceledException or ObjectDisposedException)
            {
                // shutting down
            }
            finally
            {
                lock (_gate)
                {
                    _waitingChat--;
                }
            }
        }
    }

    private async Task TellNotShownAsync(ISessionContext context, string viewerId)
    {
        lock (_gate)
        {
            if (!_toldNotShown.Add(viewerId))
            {
                return;
            }
        }

        await TellAsync(context, viewerId, new SessionPayload { ChatNotShown = new ChatNotShown() }).ConfigureAwait(false);
    }

    /// <summary>
    /// Forwards a shell or file request once the session window is connected (it may still be starting). Without one –
    /// nobody logged on, or it could not start within <see cref="StartTimeout"/> – the request is refused, so the
    /// supporter sees "refused" instead of a terminal that never opens or an offer that waits for minutes.
    /// </summary>
    private async Task ForwardOnceStartedAsync(ISessionContext context, string viewerId, SessionPayload payload, byte[] message)
    {
        try
        {
            if (await WaitForConnectionAsync(_disposed.Token).ConfigureAwait(false) is not null && await TrySendAsync(message).ConfigureAwait(false))
            {
                return;
            }
        }
        catch (Exception ex) when (ex is OperationCanceledException or ObjectDisposedException)
        {
            return; // shutting down
        }

        await RefuseAsync(context, viewerId, payload).ConfigureAwait(false);
    }

    /// <summary>Answers a shell or file request the session window cannot take: "could not be started" / nobody to ask.</summary>
    private async Task RefuseAsync(ISessionContext context, string viewerId, SessionPayload payload)
    {
        var refusal = payload.BodyCase == SessionPayload.BodyOneofCase.ShellOpen
            ? new SessionPayload { ShellExit = new ShellExit { ShellId = payload.ShellOpen.ShellId, ExitCode = -1 } }
            : new SessionPayload { FileCancel = new FileCancel { TransferId = payload.FileOffer.TransferId, Reason = NoUserReason } };
        _work.Observe(viewerId, refusal);
        await TellAsync(context, viewerId, refusal).ConfigureAwait(false);
    }

    private async Task TellAsync(ISessionContext context, string viewerId, SessionPayload payload)
    {
        try
        {
            await context.SendAsync(viewerId, payload, _disposed.Token).ConfigureAwait(false);
        }
        catch (Exception ex) when (ex is OperationCanceledException or ObjectDisposedException or IOException)
        {
            // shutting down or disconnected
        }
    }

    private static byte[] AssignedMessage(string operatorName, ConsentPolicy policy) => BridgeProtocol.Build(BridgeMessageType.SessionAssigned, w =>
    {
        w.Write(operatorName);
        w.Write((int)policy);
    });

    private static byte[] StatusMessage(AgentStatus status, string? detail) => BridgeProtocol.Build(BridgeMessageType.Status, w =>
    {
        w.Write((int)status);
        w.Write(detail ?? string.Empty);
    });

    private static byte[] RecordingMessage(bool recording) => BridgeProtocol.Build(BridgeMessageType.Recording, w => w.Write(recording));

    private static byte[] SupportersMessage(IReadOnlyCollection<string> names) =>
        BridgeProtocol.Build(BridgeMessageType.Supporters, w => BridgeProtocol.WriteStrings(w, names));

    private async Task<IUserSessionConnection?> WaitForConnectionAsync(CancellationToken cancellationToken)
    {
        var starting = StartAsync();
        try
        {
            return await starting.WaitAsync(StartTimeout, cancellationToken).ConfigureAwait(false);
        }
        catch (TimeoutException)
        {
            return null;
        }
    }

    /// <param name="sessionGoesOn">
    /// Only the session window was lost (log-off, crash): the session's context stays, so a window started later can
    /// learn the supporters who are still connected.
    /// </param>
    private async Task StopAsync(bool sessionGoesOn = false)
    {
        IUserSessionConnection? connection;
        lock (_gate)
        {
            connection = _connection;
            _connection = null;
            _starting = null;
            if (!sessionGoesOn)
            {
                _context = null;
                _viewSettings.Clear();
                _toldNotShown.Clear();
            }

            _generation++;
        }

        _work.Clear();

        foreach (var consent in _consents.Values)
        {
            consent.TrySetResult(false);
        }

        foreach (var still in _stills.Values)
        {
            still.TrySetResult(null);
        }

        if (connection is not null)
        {
            await connection.DisposeAsync().ConfigureAwait(false);
        }
    }

    private async Task SendAsync(byte[] message) => _ = await TrySendAsync(message).ConfigureAwait(false);

    /// <summary>Writes to the session window; <c>false</c> if there is none or it is gone.</summary>
    private async Task<bool> TrySendAsync(byte[] message)
    {
        var connection = Volatile.Read(ref _connection);
        if (connection is null)
        {
            return false;
        }

        try
        {
            await _writeLock.WaitAsync(_disposed.Token).ConfigureAwait(false);
            try
            {
                using var limit = CancellationTokenSource.CreateLinkedTokenSource(_disposed.Token);
                limit.CancelAfter(_writeTimeout);
                await BridgeProtocol.WriteAsync(connection.Stream, message, limit.Token).ConfigureAwait(false);
                return true;
            }
            finally
            {
                _writeLock.Release();
            }
        }
        catch (OperationCanceledException) when (!_disposed.IsCancellationRequested)
        {
            // The window's process hangs (or was suspended by the user): the pipe is full and nobody reads it. Waiting on
            // would stop this device's whole connection – also heartbeats and the end of the session. A new one starts.
            _ = LoseAsync(connection);
            return false;
        }
        catch (Exception ex) when (ex is IOException or ObjectDisposedException or OperationCanceledException)
        {
            return false; // the user-session process is gone; the read loop cleans up
        }
    }

    private async Task ReadLoopAsync(IUserSessionConnection connection)
    {
        try
        {
            while (true)
            {
                var message = await BridgeProtocol.ReadAsync(connection.Stream, _disposed.Token).ConfigureAwait(false);
                if (message is null)
                {
                    break;
                }

                await HandleMessageAsync(message).ConfigureAwait(false);
            }
        }
        catch (Exception ex) when (ex is IOException or ObjectDisposedException or OperationCanceledException
            or InvalidDataException or EndOfStreamException or FormatException or InvalidProtocolBufferException)
        {
            // closed, or the user-session process sent garbage: drop it
        }

        // Not stopped by the service: the user logged off or the process died.
        await LoseAsync(connection).ConfigureAwait(false);
    }

    /// <summary>
    /// The session window <paramref name="connection"/> is gone or no longer wanted while the session goes on: its
    /// shells and transfers are gone too – tell the viewers, so no terminal or transfer waits for it forever.
    /// </summary>
    private async Task LoseAsync(IUserSessionConnection connection)
    {
        if (!ReferenceEquals(Volatile.Read(ref _connection), connection))
        {
            return; // already stopped or replaced
        }

        var endings = _work.TakeEndings();
        var context = _context;
        await StopAsync(sessionGoesOn: true).ConfigureAwait(false);
        await TellViewersAsync(context, endings).ConfigureAwait(false);
    }

    private async Task TellViewersAsync(ISessionContext? context, IReadOnlyList<(string ViewerId, SessionPayload Payload)> endings)
    {
        if (context is null)
        {
            return;
        }

        foreach (var (viewerId, payload) in endings)
        {
            try
            {
                await context.SendAsync(viewerId.Length == 0 ? null : viewerId, payload, _disposed.Token).ConfigureAwait(false);
            }
            catch (Exception ex) when (ex is OperationCanceledException or ObjectDisposedException or IOException)
            {
                return; // shutting down or disconnected
            }
        }
    }

    /// <summary>Messages from the user's session. That process runs with user rights: only these few requests are accepted.</summary>
    private async Task HandleMessageAsync(byte[] message)
    {
        using var reader = new BinaryReader(new MemoryStream(message));
        switch ((BridgeMessageType)reader.ReadByte())
        {
            case BridgeMessageType.Payload:
                var viewerId = BridgeProtocol.ReadString(reader);
                var payload = SessionPayload.Parser.ParseFrom(reader.ReadBytes(Math.Clamp(reader.ReadInt32(), 0, BridgeProtocol.MaxMessageSize)));
                if (IsForwarded(PayloadChannels.For(payload)) && _context is { } context)
                {
                    if (payload.BodyCase == SessionPayload.BodyOneofCase.ChatMessage)
                    {
                        payload.ChatMessage.FromSupporter = false; // the user's process speaks for the user only
                    }

                    _work.Observe(viewerId, payload);
                    await context.SendAsync(viewerId.Length == 0 ? null : viewerId, payload, _disposed.Token).ConfigureAwait(false);
                }

                break;
            case BridgeMessageType.ConsentAnswer:
                var id = reader.ReadInt32();
                var granted = reader.ReadBoolean();
                if (_consents.TryGetValue(id, out var answer))
                {
                    answer.TrySetResult(granted);
                }

                break;
            case BridgeMessageType.EndSession:
                EndSessionRequested?.Invoke(this, EventArgs.Empty);
                break;
            case BridgeMessageType.StillResponse:
                var stillId = reader.ReadInt32();
                var still = BridgeProtocol.ReadStill(reader);
                if (_stills.TryGetValue(stillId, out var waiting))
                {
                    // That process runs with user rights: only a plausible JPEG goes into the recording.
                    waiting.TrySetResult(still is not null && RecordingStills.IsPlausible(still) ? still : null);
                }

                break;
            default:
                throw new InvalidDataException("Unexpected message from the user session.");
        }
    }
}
