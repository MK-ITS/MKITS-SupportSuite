// SPDX-License-Identifier: AGPL-3.0-only
// Copyright (C) MK-ITSolutions and contributors

using MKITS.SupportSuite.Agent.Core.Sessions;
using MKITS.SupportSuite.Common.Protocol.V0;

namespace MKITS.SupportSuite.Agent.Core.Features;

/// <summary>
/// Keeps the computer and its screen awake while a supporter is connected: one who only watches (a long installation)
/// sends no input, so the computer went to sleep in the middle of the session. It asks the operating system for that in
/// the background, so nobody waits for it, and goes without if that fails.
/// </summary>
/// <param name="hold">Asks the operating system; disposing the result takes it back. <c>null</c> if it is not possible.</param>
/// <param name="linger">How long it stays awake after the last supporter left (default <see cref="Linger"/>).</param>
public sealed class KeepAwakeHandler(Func<Task<IDisposable?>> hold, TimeSpan? linger = null) : ISessionChannelHandler, IDisposable
{
    /// <summary>
    /// A supporter who lost the connection comes back within moments. A computer that nobody has touched for hours would
    /// fall asleep at once in between.
    /// </summary>
    internal static readonly TimeSpan Linger = TimeSpan.FromMinutes(2);

    private readonly TimeSpan _linger = linger ?? Linger;
    private readonly Lock _gate = new();
    private readonly HashSet<string> _viewers = new(StringComparer.Ordinal);
    private IDisposable? _held;
    private bool _asking;
    private bool _disposed;

    /// <summary>Incremented when the last viewer leaves or one comes; an older release does nothing.</summary>
    private int _change;

    public Task HandleAsync(ISessionContext context, string viewerId, SessionPayload payload, CancellationToken cancellationToken) => Task.CompletedTask;

    public Task OnViewerReadyAsync(ISessionContext context, string viewerId, CancellationToken cancellationToken)
    {
        lock (_gate)
        {
            _viewers.Add(viewerId);
            _change++;
            if (_held is null && !_asking && !_disposed)
            {
                _asking = true;
                _ = HoldAsync();
            }
        }

        return Task.CompletedTask;
    }

    public void OnViewerGone(string viewerId)
    {
        lock (_gate)
        {
            if (_viewers.Remove(viewerId) && _viewers.Count == 0)
            {
                _ = ReleaseLaterAsync(++_change);
            }
        }
    }

    public void Dispose()
    {
        IDisposable? held;
        lock (_gate)
        {
            _disposed = true;
            held = _held;
            _held = null;
        }

        held?.Dispose();
    }

    private async Task HoldAsync()
    {
        IDisposable? held = null;
        try
        {
            held = await Task.Run(hold).ConfigureAwait(false);
        }
        catch (Exception)
        {
            // no such service on this computer, or it does not answer: the session works without it
        }

        lock (_gate)
        {
            _asking = false;
            if (!_disposed)
            {
                _held = held;
                if (_viewers.Count == 0)
                {
                    _ = ReleaseLaterAsync(_change); // everybody left in the meantime
                }

                return;
            }
        }

        held?.Dispose();
    }

    private async Task ReleaseLaterAsync(int change)
    {
        await Task.Delay(_linger).ConfigureAwait(false);
        IDisposable? held;
        lock (_gate)
        {
            if (change != _change)
            {
                return; // somebody came back
            }

            held = _held;
            _held = null;
        }

        held?.Dispose();
    }
}
