// SPDX-License-Identifier: AGPL-3.0-only
// Copyright (C) MK-ITSolutions and contributors

using MKITS.SupportSuite.Agent.Core.Features;
using MKITS.SupportSuite.Agent.Core.Sessions;
using MKITS.SupportSuite.Agent.Linux.Platform;
using MKITS.SupportSuite.Common.Protocol.V0;

namespace MKITS.SupportSuite.Agent.Linux.Wayland;

/// <summary>
/// The Wayland desktop of the installed agent's session window (ADR-0026): opened through the portal when a session
/// is assigned (with the stored restore token, so the desktop may skip its dialog), used by the screen streamer and
/// input handler of that process. Until it is open there are no monitors and input is dropped; nothing here waits for
/// the user to answer the desktop's dialog, because the caller also delivers the supporter's chat messages ("please
/// choose your screen"). The streamer announces the screens once they are there.
/// </summary>
internal sealed class LazyWaylandDesktop(Func<CancellationToken, Task<ISharedDesktop>> open) : IScreenSource, IInputInjector, ISessionChannelHandler, IAsyncDisposable
{
    private readonly CancellationTokenSource _closing = new();
    private readonly Lock _gate = new();
    private Task<ISharedDesktop?>? _opening;
    private volatile bool _refused;

    /// <summary>Installed agent: portal with persistence, restore token in the user's state folder.</summary>
    public static LazyWaylandDesktop ForInstalledAgent()
    {
        var store = PortalTokenStore.ForCurrentUser();
        return new LazyWaylandDesktop(async cancellationToken =>
        {
            var desktop = await WaylandDesktop.StartAsync(store.Load(), persist: true, cancellationToken).ConfigureAwait(false);
            store.Save(desktop.RestoreToken);
            return desktop;
        });
    }

    /// <summary>
    /// Opens the portal session if it is not open: at the start of the session, and again when a supporter connects
    /// after a technical failure (PipeWire or the portal crashed). Once the user declined or stopped the sharing, that
    /// is final for this session – otherwise every reconnect of the supporter would ask again.
    /// </summary>
    public void Start()
    {
        lock (_gate)
        {
            if (_refused || _closing.IsCancellationRequested || _opening is { IsCompleted: false })
            {
                return;
            }

            var previous = _opening?.Result; // completed, and never faulted
            if (previous is { Stopped: false })
            {
                return;
            }

            if (previous is { StoppedByUser: true })
            {
                _refused = true;
                return;
            }

            _opening = Task.Run(() => OpenAsync(previous), CancellationToken.None);
        }
    }

    /// <summary>A supporter connected.</summary>
    public Task OnViewerReadyAsync(ISessionContext context, string viewerId, CancellationToken cancellationToken)
    {
        Start();
        return Task.CompletedTask;
    }

    public Task HandleAsync(ISessionContext context, string viewerId, SessionPayload payload, CancellationToken cancellationToken) => Task.CompletedTask;

    public IReadOnlyList<MonitorDescriptor> GetMonitors() => Ready()?.Screen.GetMonitors() ?? [];

    public EncodedFrame? Capture(uint monitorId, int quality, CancellationToken cancellationToken) =>
        Ready()?.Screen.Capture(monitorId, quality, cancellationToken);

    /// <summary>Known before the portal session is open (the viewer negotiates early).</summary>
    public IReadOnlyCollection<VideoCodec> StreamCodecs => H264Streams.Codecs;

    public EncodedFrame? CaptureStream(uint monitorId, string streamKey, VideoCodec codec, int quality, bool keyframe, CancellationToken cancellationToken) =>
        Ready()?.Screen.CaptureStream(monitorId, streamKey, codec, quality, keyframe, cancellationToken);

    public void ReleaseStream(string streamKey) => Ready()?.Screen.ReleaseStream(streamKey);

    public void MovePointer(int x, int y) => Ready()?.Input.MovePointer(x, y);

    public void SetButton(PointerButtons button, bool down) => Ready()?.Input.SetButton(button, down);

    public void Wheel(int deltaX, int deltaY) => Ready()?.Input.Wheel(deltaX, deltaY);

    /// <summary>Wayland applications repeat a held key themselves.</summary>
    public bool RepeatsHeldKeys => true;

    public void Key(string code, bool down) => Ready()?.Input.Key(code, down);

    public void Text(string text) => Ready()?.Input.Text(text);

    public void Special(SpecialKeyKind kind) => Ready()?.Input.Special(kind);

    public async ValueTask DisposeAsync()
    {
        await _closing.CancelAsync().ConfigureAwait(false);
        Task<ISharedDesktop?>? opening;
        lock (_gate)
        {
            opening = _opening;
        }

        if (opening is not null && await opening.ConfigureAwait(false) is { } desktop)
        {
            await desktop.DisposeAsync().ConfigureAwait(false);
        }

        _closing.Dispose();
    }

    private async Task<ISharedDesktop?> OpenAsync(ISharedDesktop? previous)
    {
        try
        {
            if (previous is not null)
            {
                await Console.Error.WriteLineAsync("Wayland desktop lost; opening it again").ConfigureAwait(false);
                await previous.DisposeAsync().ConfigureAwait(false);
            }

            return await open(_closing.Token).ConfigureAwait(false);
        }
        catch (Platform.DesktopUnavailableException ex)
        {
            _refused = ex.InnerException is PortalRequestException { Cancelled: true };
            await Console.Error.WriteLineAsync($"Wayland desktop not available: {ex.Code} – {ex.Message}").ConfigureAwait(false);
            return null;
        }
        catch (OperationCanceledException)
        {
            return null;
        }
        catch (Exception ex)
        {
            // never fault the task: every capture and input call looks at it
            await Console.Error.WriteLineAsync($"Wayland desktop failed: {ex.GetType().Name}: {ex.Message}").ConfigureAwait(false);
            return null;
        }
    }

    /// <summary>The desktop if it is open; never waits.</summary>
    private ISharedDesktop? Ready()
    {
        lock (_gate)
        {
            return _opening is { IsCompletedSuccessfully: true } opened ? opened.Result : null;
        }
    }
}
