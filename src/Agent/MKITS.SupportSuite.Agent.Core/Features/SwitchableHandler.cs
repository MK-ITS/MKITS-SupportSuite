// SPDX-License-Identifier: AGPL-3.0-only
// Copyright (C) MK-ITSolutions and contributors

using System.Collections.Concurrent;
using MKITS.SupportSuite.Agent.Core.Sessions;
using MKITS.SupportSuite.Common.Protocol.V0;

namespace MKITS.SupportSuite.Agent.Core.Features;

/// <summary>
/// Passes payloads and ready viewers to <paramref name="inner"/> handlers only while <paramref name="enabled"/> is true –
/// e.g. the service's own screen and input while the desktop is not handled in the user's session. Departures are
/// always passed on, so nothing stays pressed or registered. Recording stills of the inner handlers are offered only
/// while enabled, too. When <paramref name="enabled"/> changes during a session, <see cref="RefreshAsync"/> moves the
/// ready viewers: off – the inner handlers let them go; on – they get them as ready again (monitor list, stream), with
/// the viewer's last quality settings (codec, frame rate), which the viewer sends only at its start or on a change.
/// </summary>
public sealed class SwitchableHandler(Func<bool> enabled, params ISessionChannelHandler[] inner) : ISessionChannelHandler, IRecordingStillSource
{
    /// <summary>Ready viewers, and whether the inner handlers have them.</summary>
    private readonly ConcurrentDictionary<string, (ISessionContext Context, bool HandedOver)> _ready = new(StringComparer.Ordinal);
    /// <summary>Bound for repeating a replay while the viewer keeps changing its settings.</summary>
    internal const int MaxReplays = 4;

    private readonly ConcurrentDictionary<string, SessionPayload> _quality = new(StringComparer.Ordinal);
    private readonly Lock _gate = new();
    private Task _refreshing = Task.CompletedTask;

    /// <summary>Hands the ready viewers to the inner handlers or takes them away, after <c>enabled</c> changed.</summary>
    public Task RefreshAsync(CancellationToken cancellationToken)
    {
        lock (_gate)
        {
            _refreshing = RefreshAfterAsync(_refreshing, cancellationToken); // one after the other
            return _refreshing;
        }
    }

    private async Task RefreshAfterAsync(Task previous, CancellationToken cancellationToken)
    {
        await previous.ContinueWith(static _ => { }, CancellationToken.None, TaskContinuationOptions.None, TaskScheduler.Default).ConfigureAwait(false);
        var now = enabled();
        foreach (var (viewerId, ready) in _ready)
        {
            if (ready.HandedOver == now || !_ready.TryUpdate(viewerId, (ready.Context, now), ready))
            {
                continue; // already right, or the viewer just left or became ready again
            }

            if (!now)
            {
                LetGo(viewerId);
                continue;
            }

            try
            {
                foreach (var handler in inner)
                {
                    await handler.OnViewerReadyAsync(ready.Context, viewerId, cancellationToken).ConfigureAwait(false);
                }

                await ReplayQualityAsync(ready.Context, viewerId, cancellationToken).ConfigureAwait(false);
            }
            catch (Exception ex) when (ex is IOException or OperationCanceledException or ObjectDisposedException or InvalidOperationException)
            {
                // Undo the partial hand-over; the next refresh tries again.
                _ready.TryUpdate(viewerId, (ready.Context, false), (ready.Context, true));
                LetGo(viewerId);
                continue;
            }

            if (!_ready.ContainsKey(viewerId))
            {
                LetGo(viewerId); // left while it was being handed over: its departure reached the handlers too early
            }
        }
    }

    /// <summary>
    /// Replays the viewer's last quality settings. A newer setting can arrive meanwhile and reach the handlers first:
    /// then the replay repeats with it, so the newest is always applied last.
    /// </summary>
    private async Task ReplayQualityAsync(ISessionContext context, string viewerId, CancellationToken cancellationToken)
    {
        SessionPayload? applied = null;
        for (var round = 0; round < MaxReplays && _quality.TryGetValue(viewerId, out var latest) && !ReferenceEquals(latest, applied); round++)
        {
            foreach (var handler in inner)
            {
                await handler.HandleAsync(context, viewerId, latest, cancellationToken).ConfigureAwait(false);
            }

            applied = latest;
        }
    }

    private void LetGo(string viewerId)
    {
        foreach (var handler in inner)
        {
            handler.OnViewerGone(viewerId);
        }
    }

    public EncodedFrame? CaptureStill(CancellationToken cancellationToken) =>
        enabled() ? RecordingStills.First(inner.OfType<IRecordingStillSource>(), cancellationToken) : null;

    public async Task HandleAsync(ISessionContext context, string viewerId, SessionPayload payload, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(payload);
        if (payload.BodyCase == SessionPayload.BodyOneofCase.QualitySettings)
        {
            _quality[viewerId] = payload; // also while off: needed when the screen comes back here
        }

        if (!enabled())
        {
            return;
        }

        foreach (var handler in inner)
        {
            await handler.HandleAsync(context, viewerId, payload, cancellationToken).ConfigureAwait(false);
        }
    }

    public async Task OnViewerReadyAsync(ISessionContext context, string viewerId, CancellationToken cancellationToken)
    {
        var handOver = enabled();
        _ready[viewerId] = (context, handOver);
        if (!handOver)
        {
            return;
        }

        foreach (var handler in inner)
        {
            await handler.OnViewerReadyAsync(context, viewerId, cancellationToken).ConfigureAwait(false);
        }
    }

    public void OnViewerGone(string viewerId)
    {
        _ready.TryRemove(viewerId, out _);
        _quality.TryRemove(viewerId, out _);
        foreach (var handler in inner)
        {
            handler.OnViewerGone(viewerId);
        }
    }
}
