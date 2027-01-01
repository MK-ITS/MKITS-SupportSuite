// SPDX-License-Identifier: AGPL-3.0-only
// Copyright (C) MK-ITSolutions and contributors

using MKITS.SupportSuite.Agent.Core.Bridge;
using MKITS.SupportSuite.Agent.Core.Features;
using MKITS.SupportSuite.Agent.Core.Logging;
using MKITS.SupportSuite.Agent.Core.Sessions;
using MKITS.SupportSuite.Agent.Linux.Platform;
using MKITS.SupportSuite.Agent.Linux.Wayland;
using MKITS.SupportSuite.Common.Protocol.V0;
using MKITS.SupportSuite.Common.Transport;

namespace MKITS.SupportSuite.Agent.Linux.Gui;

/// <summary>What runs behind the session window: an own ad-hoc session, or the bridge to the installed agent's service.</summary>
internal interface ISessionHost : IAsyncDisposable
{
    /// <summary>Where chat messages, files and clipboard changes from this window are sent (<c>null</c> before the session runs).</summary>
    ISessionContext? Context { get; }

    /// <summary>Runs until the session is over; returns an error code if it failed.</summary>
    Task<string?> RunAsync(CancellationToken cancellationToken);

    /// <summary>The user ends the session.</summary>
    Task EndAsync(CancellationToken cancellationToken);

    /// <summary>The server accepted the code of an ad-hoc session (it cannot be used again).</summary>
    bool WasConnected { get; }
}

/// <summary>
/// Ad-hoc client: the window's own connection to the server with the desktop's screen/input (X11, or Wayland via the
/// portal – opened first, so the desktop's sharing dialog comes before the connection) and the PTY shell (user's rights).
/// </summary>
internal sealed class AdHocSessionHost(
    AgentSessionOptions options, Func<CancellationToken, Task<IDesktopAccess>> openDesktop, IAgentUserInterface ui, IEnumerable<ISessionChannelHandler> userHandlers)
    : ISessionHost
{
    private readonly CancellationTokenSource _endedByUser = new();
    private AgentSession? _session;
    private IDesktopAccess? _desktop;

    public ISessionContext? Context => _session;

    public bool WasConnected => _session?.WasConnected == true;

    public async Task<string?> RunAsync(CancellationToken cancellationToken)
    {
        try
        {
            using var opening = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken, _endedByUser.Token);
            _desktop = await openDesktop(opening.Token).ConfigureAwait(false);
            opening.Token.ThrowIfCancellationRequested();
        }
        catch (DesktopUnavailableException ex)
        {
            return ex.Code;
        }
        catch (OperationCanceledException) when (_endedByUser.IsCancellationRequested && !cancellationToken.IsCancellationRequested)
        {
            // "End session" while the desktop still asked which screen to share: nothing was connected yet, and nothing may
            // start once that question is answered.
            ui.OnStatusChanged(AgentStatus.Ended, "ended_by_customer");
            return null;
        }

        await using var streamer = new ScreenStreamer(_desktop.Screen);
        await using var shells = new ShellHandler(new PtyShellHost());
        _session = new AgentSession(
            options, new ClientWebSocketConnector(), ui,
            [streamer, new QueuedInput(new InputHandler(_desktop.Input, _desktop.Screen)), .. userHandlers, shells]);
        if (_endedByUser.IsCancellationRequested)
        {
            await _session.EndAsync().ConfigureAwait(false); // ended while the session was being created
        }

        var result = await _session.RunAsync(cancellationToken).ConfigureAwait(false);
        return result.Succeeded ? null : result.ErrorCode ?? string.Empty;
    }

    public async Task EndAsync(CancellationToken cancellationToken)
    {
        await _endedByUser.CancelAsync().ConfigureAwait(false);
        if (_session is { } session)
        {
            await session.EndAsync().ConfigureAwait(false);
        }
    }

    public async ValueTask DisposeAsync()
    {
        if (_session is not null)
        {
            await _session.DisposeAsync().ConfigureAwait(false);
        }

        if (_desktop is not null)
        {
            await _desktop.DisposeAsync().ConfigureAwait(false);
        }

        _endedByUser.Dispose();
    }
}

/// <summary>
/// Installed agent (ADR-0025): the window runs in the user's session, started by the service, and talks to it over
/// the given stream. Chat, clipboard and files run here with the user's rights; screen, input and the shell
/// stay in the service – except on Wayland, where only this process can reach the portal: then the given <see cref="LazyWaylandDesktop"/>
/// provides screen and input here (opened when the session is assigned) and the service forwards those channels (ADR-0026).
/// </summary>
internal sealed class BridgeSessionHost : ISessionHost
{
    private readonly Stream _stream;
    private readonly LazyWaylandDesktop? _desktop;
    private readonly ScreenStreamer? _streamer;
    private readonly BridgeClient _client;

    public BridgeSessionHost(Stream stream, IAgentUserInterface ui, IReadOnlyList<ISessionChannelHandler> userHandlers, LazyWaylandDesktop? desktop)
    {
        _stream = stream;
        _desktop = desktop;
        List<ISessionChannelHandler> handlers = [.. userHandlers];
        if (desktop is not null)
        {
            handlers.Add(desktop); // before the streamer: opens the desktop again if it got lost
            _streamer = new ScreenStreamer(desktop);
            handlers.Add(_streamer);
            handlers.Add(new QueuedInput(new InputHandler(desktop, desktop)));
            ui = new AssignmentHook(ui, desktop.Start);
        }

        _client = new BridgeClient(stream, ui, handlers, _streamer is null ? null : _streamer.CaptureStill,
            new LineLoggerProvider(Console.Error.WriteLine, timestamps: false).CreateLogger(nameof(BridgeClient))); // standard error: the service's journal
    }

    public ISessionContext? Context => _client;

    public bool WasConnected => true;

    public async Task<string?> RunAsync(CancellationToken cancellationToken)
    {
        // The pipe is read on the thread pool; the UI thread only receives the posted results.
        await Task.Run(() => _client.RunAsync(cancellationToken), cancellationToken).ConfigureAwait(false);
        return null;
    }

    public Task EndAsync(CancellationToken cancellationToken) => _client.EndSessionAsync(cancellationToken);

    public async ValueTask DisposeAsync()
    {
        _client.Dispose();
        if (_streamer is not null)
        {
            await _streamer.DisposeAsync().ConfigureAwait(false);
        }

        if (_desktop is not null)
        {
            await _desktop.DisposeAsync().ConfigureAwait(false);
        }

        await _stream.DisposeAsync().ConfigureAwait(false);
    }

    /// <summary>Opens the desktop as soon as a session is assigned (before consent and viewers), then passes everything on.</summary>
    private sealed class AssignmentHook(IAgentUserInterface inner, Action assigned) : IAgentUserInterface
    {
        public Task<bool> RequestConsentAsync(ConsentPrompt prompt, CancellationToken cancellationToken) => inner.RequestConsentAsync(prompt, cancellationToken);

        public void OnStatusChanged(AgentStatus status, string? detail) => inner.OnStatusChanged(status, detail);

        public void OnSupportersChanged(IReadOnlyList<string> displayNames) => inner.OnSupportersChanged(displayNames);

        public void OnSecurityCode(string supporterDisplayName, string securityCode) => inner.OnSecurityCode(supporterDisplayName, securityCode);

        public void OnRecordingChanged(bool recording) => inner.OnRecordingChanged(recording);

        public void OnSessionAssigned(string operatorName, ConsentPolicy policy)
        {
            assigned();
            inner.OnSessionAssigned(operatorName, policy);
        }
    }
}
