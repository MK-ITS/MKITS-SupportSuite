// SPDX-License-Identifier: AGPL-3.0-only
// Copyright (C) MK-ITSolutions and contributors

namespace MKITS.SupportSuite.Common.Transport;

/// <summary>
/// Sends messages one after another on a connection that several parties share. A caller can give up waiting at any time,
/// but a message whose sending has started is always sent completely: canceling the write itself would leave half a message
/// on a pipe, and on a WebSocket it aborts the connection – closing one terminal, or canceling one file, then
/// disconnected everybody.
/// </summary>
public sealed class SendQueue : IDisposable
{
    private readonly SemaphoreSlim _turn = new(1, 1);

    /// <summary>
    /// Runs <paramref name="send"/> when it is its turn. <paramref name="cancellationToken"/> ends the wait: before the
    /// turn nothing is sent, afterwards the send goes on in the background and the next one waits for it.
    /// </summary>
    public async Task RunAsync(Func<Task> send, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(send);

        await _turn.WaitAsync(cancellationToken).ConfigureAwait(false);
        var sending = SendAndReleaseAsync(send);
        try
        {
            await sending.WaitAsync(cancellationToken).ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (!sending.IsCompleted)
        {
            // Nobody waits for it any more; whoever reads the connection notices if it failed.
            _ = sending.ContinueWith(static t => _ = t.Exception, CancellationToken.None, TaskContinuationOptions.OnlyOnFaulted, TaskScheduler.Default);
            throw;
        }
    }

    public void Dispose() => _turn.Dispose();

    private async Task SendAndReleaseAsync(Func<Task> send)
    {
        try
        {
            await send().ConfigureAwait(false);
        }
        finally
        {
            try
            {
                _turn.Release();
            }
            catch (ObjectDisposedException)
            {
                // the connection was closed during the send
            }
        }
    }
}
