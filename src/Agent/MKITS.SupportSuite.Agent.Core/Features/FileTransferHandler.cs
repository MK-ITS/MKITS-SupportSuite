// SPDX-License-Identifier: AGPL-3.0-only
// Copyright (C) MK-ITSolutions and contributors

using System.Collections.Concurrent;
using System.Security.Cryptography;
using Google.Protobuf;
using MKITS.SupportSuite.Agent.Core.Sessions;
using MKITS.SupportSuite.Common.Files;
using MKITS.SupportSuite.Common.Protocol.V0;

namespace MKITS.SupportSuite.Agent.Core.Features;

/// <summary>The end user's side of file transfers (platform UI).</summary>
public interface IFileTransferUi
{
    /// <summary>Folder for received files (e.g. the user's Downloads folder).</summary>
    string DownloadDirectory { get; }

    /// <summary>Asks the end user whether to accept an incoming file. <paramref name="fileName"/> is already sanitized.</summary>
    Task<bool> ConfirmIncomingAsync(string fileName, long size, CancellationToken cancellationToken);

    /// <summary>A file was received completely and verified.</summary>
    void OnFileReceived(string path);

    /// <summary>A transfer failed or was cancelled (for a short notice in the UI).</summary>
    void OnTransferFailed(string fileName, string reason);
}

/// <summary>
/// File transfer in both directions (docs/protocol.md §5, threat T14): incoming files are accepted only after the
/// end user agreed, names are sanitized, chunks must arrive in order and within the announced size, the SHA-256 is
/// verified, and the file only gets its final name after verification (no half-written files). Files are never
/// executed or opened automatically. A transfer in either direction stops when the other side cancels it (also after
/// accepting) or leaves, and a local storage error cancels it instead of breaking the session. Flow control: received
/// chunks are acknowledged (<c>FileAck</c>), and at most <see cref="TransferFiles.AckWindow"/> bytes are sent ahead of the
/// receiver's acknowledgment – the relay disconnects a peer it cannot deliver to fast enough.
/// </summary>
public sealed class FileTransferHandler(IFileTransferUi ui, TimeProvider? timeProvider = null) : ISessionChannelHandler
{
    public const int ChunkSize = TransferFiles.ChunkSize;
    public const long MaxFileSize = TransferFiles.MaxFileSize;
    internal const int MaxConcurrentIncoming = 3;
    internal static readonly TimeSpan DecisionTimeout = TransferFiles.DecisionTimeout;
    internal static readonly TimeSpan QuestionTimeout = TransferFiles.QuestionTimeout;

    /// <summary>The viewer said no, left or did not answer: nothing more to explain.</summary>
    private const string Declined = "";
    private const Common.Protocol.ViewerPermissions FilesPermission = Common.Protocol.ViewerPermissions.Files;

    private readonly TimeProvider _timeProvider = timeProvider ?? TimeProvider.System;
    private readonly ConcurrentDictionary<string, Incoming> _incoming = new(StringComparer.Ordinal);

    /// <summary>Offers the end user is being asked about; completed when the viewer withdraws the offer or leaves.</summary>
    private readonly ConcurrentDictionary<string, TaskCompletionSource> _asking = new(StringComparer.Ordinal);

    /// <summary>
    /// Guards the move of an offer from <see cref="_asking"/> to <see cref="_incoming"/> against withdrawals and duplicate
    /// offers: a <c>FileCancel</c> or a departing viewer finds the offer in exactly one of the two.
    /// </summary>
    private readonly Lock _gate = new();
    /// <summary>Viewers that were offered a file: <c>null</c> once accepted, otherwise why not (<see cref="Declined"/>, or a reason to show).</summary>
    private readonly ConcurrentDictionary<string, TaskCompletionSource<string?>> _pendingDecisions = new(StringComparer.Ordinal);
    private readonly ConcurrentDictionary<string, Outgoing> _outgoing = new(StringComparer.Ordinal);

    public async Task HandleAsync(ISessionContext context, string viewerId, SessionPayload payload, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(context);
        ArgumentNullException.ThrowIfNull(payload);

        switch (payload.BodyCase)
        {
            case SessionPayload.BodyOneofCase.FileOffer:
                // The confirmation dialog may stay open for a while: never block the receive loop with it.
                _ = OfferInBackgroundAsync(context, viewerId, payload.FileOffer, cancellationToken);
                break;
            case SessionPayload.BodyOneofCase.FileChunk:
                await OnChunkAsync(context, viewerId, payload.FileChunk, cancellationToken).ConfigureAwait(false);
                break;
            case SessionPayload.BodyOneofCase.FileComplete:
                await OnCompleteAsync(context, viewerId, payload.FileComplete, cancellationToken).ConfigureAwait(false);
                break;
            case SessionPayload.BodyOneofCase.FileCancel:
                bool asked, started;
                TaskCompletionSource? withdrawn;
                Incoming cancelled;
                lock (_gate)
                {
                    asked = _asking.TryRemove(Key(viewerId, payload.FileCancel.TransferId), out withdrawn);
                    started = TryTake(viewerId, payload.FileCancel.TransferId, out cancelled);
                }

                if (asked)
                {
                    withdrawn!.TrySetResult();
                }

                if (started)
                {
                    cancelled.Discard();
                    ui.OnTransferFailed(cancelled.FileName, "cancelled");
                }

                if (_pendingDecisions.TryRemove(Key(viewerId, payload.FileCancel.TransferId), out var waiting))
                {
                    waiting.TrySetResult(string.IsNullOrEmpty(payload.FileCancel.Reason) ? Declined : payload.FileCancel.Reason); // accepted, but e.g. its disk is full
                }

                // The viewer gave up on a file it accepted (storage, checksum …): stop streaming it.
                if (_outgoing.TryGetValue(Key(viewerId, payload.FileCancel.TransferId), out var outgoing))
                {
                    outgoing.Cancel(string.IsNullOrEmpty(payload.FileCancel.Reason) ? "cancelled" : payload.FileCancel.Reason);
                }

                break;
            case SessionPayload.BodyOneofCase.FileAck:
                if (_outgoing.TryGetValue(Key(viewerId, payload.FileAck.TransferId), out var acknowledged))
                {
                    acknowledged.Acknowledge(payload.FileAck.Received);
                    if (payload.FileAck.Saved)
                    {
                        acknowledged.MarkSaved();
                    }
                }

                break;
            case SessionPayload.BodyOneofCase.FileDecision:
                // Only the viewer that was asked can answer for itself.
                if (_pendingDecisions.TryRemove(Key(viewerId, payload.FileDecision.TransferId), out var decision))
                {
                    decision.TrySetResult(payload.FileDecision.Accepted ? null : Declined);
                }

                break;
            default:
                break;
        }
    }

    public void OnViewerGone(string viewerId)
    {
        var prefix = viewerId + "/";
        var questions = new List<TaskCompletionSource>();
        var transfers = new List<Incoming>();
        lock (_gate)
        {
            foreach (var key in _asking.Keys.Where(k => k.StartsWith(prefix, StringComparison.Ordinal)).ToList())
            {
                if (_asking.TryRemove(key, out var question))
                {
                    questions.Add(question);
                }
            }

            foreach (var key in _incoming.Keys.Where(k => k.StartsWith(prefix, StringComparison.Ordinal)).ToList())
            {
                if (_incoming.TryRemove(key, out var transfer))
                {
                    transfers.Add(transfer);
                }
            }
        }

        questions.ForEach(q => q.TrySetResult()); // a later "accept" must not create a file nobody sends
        transfers.ForEach(t => t.Discard());

        // A viewer that left cannot answer or receive anymore: do not wait for it, do not stream into the void.
        foreach (var key in _pendingDecisions.Keys.Where(k => k.StartsWith(prefix, StringComparison.Ordinal)).ToList())
        {
            if (_pendingDecisions.TryRemove(key, out var decision))
            {
                decision.TrySetResult(Declined);
            }
        }

        foreach (var (key, outgoing) in _outgoing)
        {
            if (key.StartsWith(prefix, StringComparison.Ordinal))
            {
                outgoing.Cancel("connection");
            }
        }
    }

    /// <summary>
    /// Whether a supporter is connected who may receive files: the UI says so before a file is chosen (and again after,
    /// as the supporter may leave while the file dialog is open), instead of offering it to nobody.
    /// </summary>
    public static bool HasReceiver(ISessionContext context)
    {
        ArgumentNullException.ThrowIfNull(context);
        return context.ReadyViewerIdsWith(FilesPermission).Count > 0;
    }

    /// <summary>
    /// Sends a local file chosen by the end user to one viewer, or to every ready viewer when <paramref name="viewerId"/>
    /// is <c>null</c>. Each viewer decides on its own; the content is sent only to viewers that accepted.
    /// Returns <c>true</c> if at least one viewer received the file completely.
    /// </summary>
    public async Task<bool> SendFileAsync(ISessionContext context, string? viewerId, string path, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(context);
        ArgumentException.ThrowIfNullOrEmpty(path);

        var info = new FileInfo(path);

        // Only viewers allowed to receive files: the engine drops file payloads to the others, so their decision would
        // never come and the sender would wait for nothing.
        var receivers = context.ReadyViewerIdsWith(FilesPermission);
        var targets = viewerId is null ? receivers.ToList() : receivers.Where(r => r == viewerId).ToList();
        if (info.Exists && info.Length > MaxFileSize)
        {
            ui.OnTransferFailed(info.Name, "too_large"); // a reason, not just "not sent"
            return false;
        }

        if (!info.Exists || targets.Count == 0)
        {
            return false;
        }

        var transferId = Guid.NewGuid().ToString("N");
        var decisions = targets.ToDictionary(t => t, t => RegisterDecision(t, transferId), StringComparer.Ordinal);
        try
        {
            var offer = new SessionPayload
            {
                FileOffer = new FileOffer { TransferId = transferId, Name = SanitizeFileName(info.Name), Size = (ulong)info.Length },
            };
            foreach (var target in targets)
            {
                await context.SendAsync(target, offer, cancellationToken).ConfigureAwait(false);
            }

            var sent = false;
            foreach (var (target, decision) in decisions)
            {
                string? refusal;
                try
                {
                    refusal = await decision.Task.WaitAsync(DecisionTimeout, _timeProvider, cancellationToken).ConfigureAwait(false);
                }
                catch (TimeoutException)
                {
                    refusal = Declined;
                }

                if (refusal is not null && refusal != Declined)
                {
                    ui.OnTransferFailed(info.Name, refusal);
                }

                if (refusal is null && await StreamFileAsync(context, target, transferId, path, info.Length, cancellationToken).ConfigureAwait(false))
                {
                    sent = true;
                }
            }

            return sent;
        }
        finally
        {
            foreach (var target in targets)
            {
                _pendingDecisions.TryRemove(Key(target, transferId), out _);
            }
        }
    }

    private TaskCompletionSource<string?> RegisterDecision(string viewerId, string transferId)
    {
        var decision = new TaskCompletionSource<string?>(TaskCreationOptions.RunContinuationsAsynchronously);
        _pendingDecisions[Key(viewerId, transferId)] = decision;
        return decision;
    }

    /// <summary>Streams the file to one viewer; <c>false</c> if the viewer cancelled or left, or the file could not be read.</summary>
    private async Task<bool> StreamFileAsync(ISessionContext context, string viewerId, string transferId, string path, long size, CancellationToken cancellationToken)
    {
        var key = Key(viewerId, transferId);
        var name = SanitizeFileName(Path.GetFileName(path));
        using var outgoing = new Outgoing(cancellationToken);
        _outgoing[key] = outgoing;
        try
        {
            using var hash = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
            var buffer = new byte[ChunkSize];
            // Shared for writing too: a log file another program still writes can be sent (FileShare.Read refused it).
            var stream = new FileStream(path, FileMode.Open, FileAccess.Read, TransferFiles.ReadShare, ChunkSize, useAsync: true);
            await using (stream.ConfigureAwait(false))
            {
                // Exactly the size announced in the offer: a file that grows meanwhile is cut there (more would be
                // refused as an invalid chunk), one that shrinks fails with "io".
                long offset = 0;
                while (offset < size)
                {
                    await outgoing.WaitForWindowAsync((ulong)offset, _timeProvider).ConfigureAwait(false);
                    var read = await stream.ReadAsync(buffer.AsMemory(0, (int)Math.Min(buffer.Length, size - offset)), outgoing.Token).ConfigureAwait(false);
                    if (read == 0)
                    {
                        throw new IOException("The file became shorter while it was sent.");
                    }

                    hash.AppendData(buffer, 0, read);
                    await context.SendAsync(viewerId, new SessionPayload
                    {
                        FileChunk = new FileChunk { TransferId = transferId, Offset = (ulong)offset, Data = ByteString.CopyFrom(buffer, 0, read) },
                    }, outgoing.Token).ConfigureAwait(false);
                    offset += read;
                }
            }

            outgoing.Token.ThrowIfCancellationRequested(); // a cancel during the last chunk: no FileComplete
            await context.SendAsync(viewerId, new SessionPayload
            {
                FileComplete = new FileComplete { TransferId = transferId, Sha256 = ByteString.CopyFrom(hash.GetHashAndReset()) },
            }, outgoing.Token).ConfigureAwait(false);

            // Sent is not saved: the viewer may still fail the checksum or have nowhere to put the file.
            await outgoing.WaitForSavedAsync(_timeProvider).ConfigureAwait(false);
            return true;
        }
        catch (OperationCanceledException) when (outgoing.Reason is { } reason && !cancellationToken.IsCancellationRequested)
        {
            ui.OnTransferFailed(name, reason);
            if (reason == Outgoing.TimeoutReason)
            {
                // The viewer is still there but stopped acknowledging: tell it, so it drops the partial file.
                await context.SendAsync(viewerId, new SessionPayload { FileCancel = new FileCancel { TransferId = transferId, Reason = reason } }, cancellationToken).ConfigureAwait(false);
            }

            return false;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            // The local file vanished or became unreadable: tell the viewer, so it does not wait for the rest.
            ui.OnTransferFailed(name, "io");
            await context.SendAsync(viewerId, new SessionPayload { FileCancel = new FileCancel { TransferId = transferId, Reason = "io" } }, cancellationToken).ConfigureAwait(false);
            return false;
        }
        finally
        {
            _outgoing.TryRemove(key, out _);
        }
    }

    /// <summary>Sanitizes a received file name (<see cref="TransferFiles.SanitizeFileName"/>).</summary>
    public static string SanitizeFileName(string? name) => TransferFiles.SanitizeFileName(name);

    private async Task OfferInBackgroundAsync(ISessionContext context, string viewerId, FileOffer offer, CancellationToken cancellationToken)
    {
        try
        {
            await OnOfferAsync(context, viewerId, offer, cancellationToken).ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            // The session ended while the customer was asked: nothing to report.
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or OperationCanceledException)
        {
            ui.OnTransferFailed(SanitizeFileName(offer.Name), "io");
        }
    }

    private async Task OnOfferAsync(ISessionContext context, string viewerId, FileOffer offer, CancellationToken cancellationToken)
    {
        var key = Key(viewerId, offer.TransferId);
        var name = SanitizeFileName(offer.Name);
        var question = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        bool admitted;
        lock (_gate)
        {
            // Open questions count toward the limit too: a viewer cannot queue up dialogs on the customer's screen.
            admitted = IsValidTransferId(offer.TransferId) && offer.Size <= MaxFileSize
                && !_incoming.ContainsKey(key) && _incoming.Count + _asking.Count < MaxConcurrentIncoming
                && _asking.TryAdd(key, question);
        }

        if (!admitted)
        {
            await DecideAsync(context, viewerId, offer.TransferId, accepted: false, cancellationToken).ConfigureAwait(false);
            return;
        }

        try
        {
            var (answer, gaveUp) = await AskAsync(name, (long)offer.Size, question, cancellationToken).ConfigureAwait(false);
            if (answer is null)
            {
                // Nobody waits for the answer any more: no decision, no file. The slot is free before the notice shows.
                lock (_gate)
                {
                    _asking.TryRemove(KeyValuePair.Create(key, question));
                }

                if (gaveUp is not null)
                {
                    ui.OnTransferFailed(name, gaveUp);
                }

                return;
            }

            bool withdrawn;
            var accepted = false;
            string? failure = null;
            lock (_gate)
            {
                // Still ours only if no FileCancel or departing viewer took it meanwhile; the file is created in the same
                // step, so a later cancel finds it in _incoming.
                withdrawn = !_asking.TryRemove(KeyValuePair.Create(key, question));
                if (!withdrawn && answer.Value)
                {
                    failure = TryCreateIncoming(key, name, (long)offer.Size);
                    accepted = failure is null;
                }
            }

            if (withdrawn)
            {
                ui.OnTransferFailed(name, "cancelled");
                return;
            }

            if (failure is not null)
            {
                // Folder not writable, disk full: the viewer hears at once that and why nothing can be sent.
                ui.OnTransferFailed(name, failure);
                await context.SendAsync(viewerId, new SessionPayload { FileCancel = new FileCancel { TransferId = offer.TransferId, Reason = failure } }, cancellationToken).ConfigureAwait(false);
                return;
            }

            await DecideAsync(context, viewerId, offer.TransferId, accepted, cancellationToken).ConfigureAwait(false);
        }
        finally
        {
            lock (_gate)
            {
                _asking.TryRemove(KeyValuePair.Create(key, question)); // the dialog threw (e.g. the session ended)
            }
        }
    }

    /// <summary>
    /// Asks the end user. No answer if it no longer matters – with the reason to show (<c>null</c>: the session ended): the
    /// viewer withdrew the offer or left, or nobody answered within <see cref="QuestionTimeout"/>. The viewer gives up
    /// after <see cref="DecisionTimeout"/> without telling the agent, so a later "accept" would create a file that never
    /// arrives (and hold one of the few slots); asking a little shorter leaves room for the network delay. The dialog is closed
    /// then; one that stays open all the same is ignored when it is answered.
    /// </summary>
    private async Task<(bool? Answer, string? GaveUp)> AskAsync(string name, long size, TaskCompletionSource question, CancellationToken cancellationToken)
    {
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        try
        {
            Task first;
            Task<bool> confirm;
            using (CustomerQuestions.Open()) // no supporter input while the customer decides
            {
                confirm = ui.ConfirmIncomingAsync(name, size, timeout.Token); // canceled below: closes a question that does not matter any more
                first = await Task.WhenAny(confirm, question.Task, Task.Delay(QuestionTimeout, _timeProvider, timeout.Token)).ConfigureAwait(false);
            }

            if (first == confirm)
            {
                try
                {
                    return (await confirm.ConfigureAwait(false), null); // the caller checks once more that the offer still stands
                }
                catch (Exception) when (!cancellationToken.IsCancellationRequested)
                {
                    // The question could not be shown: decline, so the viewer does not wait for an answer that never comes.
                    return (false, null);
                }
            }

            return question.Task.IsCompleted ? (null, "cancelled")
                : cancellationToken.IsCancellationRequested ? (null, null)
                : (null, Outgoing.TimeoutReason);
        }
        finally
        {
            await timeout.CancelAsync().ConfigureAwait(false);
        }
    }

    /// <summary>Opens the temporary file; <c>null</c>, or why it cannot be stored. Called under <see cref="_gate"/>.</summary>
    private string? TryCreateIncoming(string key, string name, long size)
    {
        var directory = ui.DownloadDirectory;
        try
        {
            var stream = TransferFiles.CreatePart(directory, name, size);
            _incoming[key] = new Incoming(name, size, stream.Name, stream, directory);
            return null;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            return TransferFiles.FailureReason(ex, directory, size);
        }
    }

    private async Task OnChunkAsync(ISessionContext context, string viewerId, FileChunk chunk, CancellationToken cancellationToken)
    {
        if (!_incoming.TryGetValue(Key(viewerId, chunk.TransferId), out var transfer))
        {
            return;
        }

        if ((long)chunk.Offset != transfer.Received || chunk.Data.Length > ChunkSize || transfer.Received + chunk.Data.Length > transfer.Size)
        {
            await FailAsync(context, viewerId, chunk.TransferId, transfer, "invalid_chunk", cancellationToken).ConfigureAwait(false);
            return;
        }

        try
        {
            await transfer.WriteAsync(chunk.Data.Memory, cancellationToken).ConfigureAwait(false);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            // Disk full, folder removed …: cancel this transfer instead of breaking the whole session.
            var reason = TransferFiles.FailureReason(ex, transfer.Directory, chunk.Data.Length);
            await FailAsync(context, viewerId, chunk.TransferId, transfer, reason, cancellationToken).ConfigureAwait(false);
            return;
        }

        // Stored: the viewer may send more (flow control).
        await context.SendAsync(viewerId, new SessionPayload { FileAck = new FileAck { TransferId = chunk.TransferId, Received = (ulong)transfer.Received } }, cancellationToken).ConfigureAwait(false);
    }

    private async Task OnCompleteAsync(ISessionContext context, string viewerId, FileComplete complete, CancellationToken cancellationToken)
    {
        if (!TryTake(viewerId, complete.TransferId, out var transfer))
        {
            return;
        }

        byte[] digest;
        try
        {
            digest = await transfer.FinishAsync().ConfigureAwait(false);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            transfer.Discard();
            ui.OnTransferFailed(transfer.FileName, "io");
            await context.SendAsync(viewerId, new SessionPayload { FileCancel = new FileCancel { TransferId = complete.TransferId, Reason = "io" } }, cancellationToken).ConfigureAwait(false);
            return;
        }

        if (transfer.Received != transfer.Size || !CryptographicOperations.FixedTimeEquals(digest, complete.Sha256.Span))
        {
            transfer.Discard();
            ui.OnTransferFailed(transfer.FileName, "checksum");
            await context.SendAsync(viewerId, new SessionPayload { FileCancel = new FileCancel { TransferId = complete.TransferId, Reason = "checksum" } }, cancellationToken).ConfigureAwait(false);
            return;
        }

        try
        {
            var finalPath = UniquePath(transfer.Directory, transfer.FileName);
            File.Move(transfer.PartPath, finalPath);
            transfer.Dispose();
            ui.OnFileReceived(finalPath);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            // Without a word the supporter would see the file as sent.
            transfer.Discard();
            ui.OnTransferFailed(transfer.FileName, "io");
            await context.SendAsync(viewerId, new SessionPayload { FileCancel = new FileCancel { TransferId = complete.TransferId, Reason = "io" } }, cancellationToken).ConfigureAwait(false);
            return;
        }

        await context.SendAsync(viewerId, new SessionPayload
        {
            FileAck = new FileAck { TransferId = complete.TransferId, Received = (ulong)transfer.Size, Saved = true },
        }, cancellationToken).ConfigureAwait(false);
    }

    private async Task FailAsync(ISessionContext context, string viewerId, string transferId, Incoming transfer, string reason, CancellationToken cancellationToken)
    {
        _incoming.TryRemove(Key(viewerId, transferId), out _);
        transfer.Discard();
        ui.OnTransferFailed(transfer.FileName, reason);
        await context.SendAsync(viewerId, new SessionPayload { FileCancel = new FileCancel { TransferId = transferId, Reason = reason } }, cancellationToken).ConfigureAwait(false);
    }

    private static Task DecideAsync(ISessionContext context, string viewerId, string transferId, bool accepted, CancellationToken cancellationToken) =>
        context.SendAsync(viewerId, new SessionPayload { FileDecision = new FileDecision { TransferId = transferId, Accepted = accepted } }, cancellationToken);

    private bool TryTake(string viewerId, string transferId, out Incoming transfer) =>
        _incoming.TryRemove(Key(viewerId, transferId), out transfer!);

    private static string Key(string viewerId, string transferId) => viewerId + "/" + transferId;

    internal static bool IsValidTransferId(string? transferId) => TransferFiles.IsValidTransferId(transferId);

    internal static string UniquePath(string directory, string fileName) => TransferFiles.UniquePath(directory, fileName);

    /// <summary>
    /// An outgoing stream that the receiving viewer can stop (FileCancel) or that ends when the viewer leaves; it sends
    /// ahead of the viewer's acknowledgments by at most <see cref="TransferFiles.AckWindow"/>.
    /// </summary>
    private sealed class Outgoing(CancellationToken sessionToken) : IDisposable
    {
        public const string TimeoutReason = "timeout";

        private readonly CancellationTokenSource _cts = CancellationTokenSource.CreateLinkedTokenSource(sessionToken);
        private string? _reason;
        private long _acknowledged;
        private TaskCompletionSource _progress = new(TaskCreationOptions.RunContinuationsAsynchronously);
        private readonly TaskCompletionSource _saved = new(TaskCreationOptions.RunContinuationsAsynchronously);

        public CancellationToken Token => _cts.Token;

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
                    // the stream just finished
                }
            }
        }

        /// <summary>The viewer stored <paramref name="received"/> bytes (acknowledgments only move forward).</summary>
        public void Acknowledge(ulong received)
        {
            var value = (long)Math.Min(received, (ulong)long.MaxValue);
            long current;
            while (value > (current = Interlocked.Read(ref _acknowledged)))
            {
                if (Interlocked.CompareExchange(ref _acknowledged, value, current) == current)
                {
                    Interlocked.Exchange(ref _progress, new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously)).TrySetResult();
                    return;
                }
            }
        }

        /// <summary>Waits until a chunk at <paramref name="offset"/> is within the window; cancels with <c>timeout</c> if acknowledgments stop.</summary>
        public async Task WaitForWindowAsync(ulong offset, TimeProvider timeProvider)
        {
            while ((long)offset - Interlocked.Read(ref _acknowledged) >= TransferFiles.AckWindow)
            {
                var progress = Volatile.Read(ref _progress);
                if ((long)offset - Interlocked.Read(ref _acknowledged) < TransferFiles.AckWindow)
                {
                    break; // acknowledged in between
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

        /// <summary>The receiver confirmed that it verified the file and stored it under its final name.</summary>
        public void MarkSaved() => _saved.TrySetResult();

        /// <summary>
        /// Waits for the receiver's confirmation after <c>FileComplete</c>. A <c>FileCancel</c> (checksum, storage)
        /// cancels instead; no answer within <see cref="TransferFiles.SaveTimeout"/> counts as sent (older receiver).
        /// </summary>
        public async Task WaitForSavedAsync(TimeProvider timeProvider)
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

    private sealed class Incoming(string fileName, long size, string partPath, FileStream stream, string directory) : IDisposable
    {
        private readonly IncrementalHash _hash = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
        private readonly SemaphoreSlim _lock = new(1, 1);

        public string FileName { get; } = fileName;

        public long Size { get; } = size;

        public string PartPath { get; } = partPath;

        public string Directory { get; } = directory;

        public long Received { get; private set; }

        public async Task WriteAsync(ReadOnlyMemory<byte> data, CancellationToken cancellationToken)
        {
            await _lock.WaitAsync(cancellationToken).ConfigureAwait(false);
            try
            {
                await stream.WriteAsync(data, cancellationToken).ConfigureAwait(false);
                _hash.AppendData(data.Span);
                Received += data.Length;
            }
            finally
            {
                _lock.Release();
            }
        }

        public async Task<byte[]> FinishAsync()
        {
            await stream.FlushAsync().ConfigureAwait(false);
            await stream.DisposeAsync().ConfigureAwait(false);
            return _hash.GetHashAndReset();
        }

        public void Dispose()
        {
            try
            {
                stream.Dispose();
            }
            finally
            {
                _hash.Dispose();
                _lock.Dispose();
            }
        }

        public void Discard()
        {
            try
            {
                Dispose();
            }
            catch (IOException)
            {
                // The last buffered write failed once more (disk full): the handle is closed all the same.
            }

            try
            {
                File.Delete(PartPath);
            }
            catch (IOException)
            {
                // best effort; the .mkits-part file is harmless
            }
        }
    }
}
