// SPDX-License-Identifier: AGPL-3.0-only
// Copyright (C) MK-ITSolutions and contributors

namespace MKITS.SupportSuite.Server.Components;

/// <summary>
/// Runs a page's reload on a fixed interval until the page is disposed, so lists of sessions and devices follow what
/// happens without the user pressing <i>Refresh</i>. A failed reload (database busy, page closing) only skips that tick.
/// Start it from <c>OnAfterRender(firstRender: true)</c>: prerendering never gets there, so no timer outlives it.
/// </summary>
public sealed class PeriodicRefresh(TimeSpan interval, Func<Task> reload, TimeProvider? timeProvider = null) : IDisposable
{
    private readonly CancellationTokenSource _stop = new();
    private int _started;

    public void Start()
    {
        if (Interlocked.Exchange(ref _started, 1) == 0)
        {
            _ = RunAsync(_stop.Token);
        }
    }

    public void Dispose()
    {
        _stop.Cancel();
        _stop.Dispose();
    }

    private async Task RunAsync(CancellationToken cancellationToken)
    {
        using var timer = new PeriodicTimer(interval, timeProvider ?? TimeProvider.System);
        try
        {
            while (await timer.WaitForNextTickAsync(cancellationToken).ConfigureAwait(false))
            {
                try
                {
                    await reload().ConfigureAwait(false);
                }
                catch (Exception) when (!cancellationToken.IsCancellationRequested)
                {
                    // Skip this tick; the next one tries again (also after a canceled database call).
                }
            }
        }
        catch (OperationCanceledException)
        {
            // Disposed: the page was closed.
        }
    }
}
