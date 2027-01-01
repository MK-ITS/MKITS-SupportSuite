// SPDX-License-Identifier: AGPL-3.0-only
// Copyright (C) MK-ITSolutions and contributors

using MKITS.SupportSuite.Common.Transport;

namespace MKITS.SupportSuite.Common.Files;

/// <summary>
/// A file on its way to the other side, which can stop it (<c>FileCancel</c>); it also ends with the session. It is sent
/// ahead of the acknowledgments by as much as the link carries, at most <see cref="TransferFiles.AckWindow"/>.
/// </summary>
/// <param name="timeProvider">The clock.</param>
/// <param name="sessionToken">Ends the transfer.</param>
public sealed class OutgoingTransfer(TimeProvider timeProvider, CancellationToken sessionToken) : IDisposable
{
    public const string TimeoutReason = "timeout";

    private const long StartWindow = 4 * TransferFiles.SmallChunkSize;
    private const long MinWindow = 2 * TransferFiles.SmallChunkSize;

    private readonly CancellationTokenSource _cts = CancellationTokenSource.CreateLinkedTokenSource(sessionToken);
    private readonly AdaptiveWindow _window = new(MinWindow, StartWindow, TransferFiles.AckWindow, timeProvider);
    private readonly TaskCompletionSource _saved = new(TaskCreationOptions.RunContinuationsAsynchronously);
    private string? _reason;
    private TaskCompletionSource _progress = new(TaskCreationOptions.RunContinuationsAsynchronously);

    public CancellationToken Token => _cts.Token;

    /// <summary>Why it was canceled.</summary>
    public string? Reason => Volatile.Read(ref _reason);

    public void Cancel(string reason)
    {
        if (Interlocked.CompareExchange(ref _reason, reason, null) is null)
        {
            try
            {
                _cts.Cancel();
            }
            catch (ObjectDisposedException)
            {
                // the transfer just finished
            }
        }
    }

    /// <summary>The receiver stored <paramref name="received"/> bytes (acknowledgments only move forward).</summary>
    public void Acknowledge(ulong received)
    {
        if (_window.Acknowledge(received))
        {
            Interlocked.Exchange(ref _progress, new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously)).TrySetResult();
        }
    }

    /// <summary>Right before a chunk is sent.</summary>
    public void Sending(int bytes) => _window.Sending(bytes);

    /// <summary>
    /// Waits until the next chunk may be sent and returns its size; cancels with <c>timeout</c> if acknowledgments stop.
    /// </summary>
    /// <param name="remaining">What is left of the file.</param>
    public async Task<int> WaitForChunkAsync(long remaining)
    {
        while (true)
        {
            var progress = Volatile.Read(ref _progress); // first: an acknowledgment in between must not be missed
            var bytes = (int)Math.Min(remaining, ChunkFor(_window.Size));
            if (_window.CanSend(bytes))
            {
                return bytes;
            }

            try
            {
                await progress.Task.WaitAsync(TransferFiles.AckTimeout, timeProvider, Token).ConfigureAwait(false);
            }
            catch (TimeoutException)
            {
                Cancel(TimeoutReason);
                Token.ThrowIfCancellationRequested();
            }
        }
    }

    /// <summary>The size of a chunk for a window.</summary>
    internal static int ChunkFor(long window) =>
        window < 2 * TransferFiles.ChunkSize ? TransferFiles.SmallChunkSize : TransferFiles.ChunkSize;

    /// <summary>The receiver confirmed that it verified the file and stored it under its final name.</summary>
    public void MarkSaved() => _saved.TrySetResult();

    /// <summary>
    /// Waits for the receiver's confirmation after <c>FileComplete</c>. A <c>FileCancel</c> (checksum, storage)
    /// cancels instead; no answer within <see cref="TransferFiles.SaveTimeout"/> counts as sent (older receiver).
    /// </summary>
    public async Task WaitForSavedAsync()
    {
        try
        {
            await _saved.Task.WaitAsync(TransferFiles.SaveTimeout, timeProvider, Token).ConfigureAwait(false);
        }
        catch (TimeoutException)
        {
            // A receiver before protocol 0.8 never confirms; it would have cancelled on a failure.
        }
    }

    public void Dispose() => _cts.Dispose();
}
