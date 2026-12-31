// SPDX-License-Identifier: AGPL-3.0-only
// Copyright (C) MK-ITSolutions and contributors

using System.Collections.Concurrent;
using System.Security.Cryptography;
using Google.Protobuf;
using MKITS.SupportSuite.Common.Files;
using MKITS.SupportSuite.Common.Protocol.V0;

namespace MKITS.SupportSuite.Viewer.Core.Files;

/// <summary>What the viewer UI does for file transfers.</summary>
public interface IFileTransferUi
{
    /// <summary>Folder for received files (e.g. the supporter's Downloads folder).</summary>
    string DownloadDirectory { get; }

    /// <summary>The customer offers a file; <paramref name="fileName"/> is already sanitized. <c>true</c> accepts it.</summary>
    Task<bool> ConfirmIncomingAsync(string fileName, long size, CancellationToken cancellationToken);

    /// <summary>Progress of a transfer in either direction.</summary>
    void OnProgress(string fileName, long done, long total);

    /// <summary>A file from the customer was received completely, verified and saved.</summary>
    void OnFileReceived(string path);

    /// <summary>A transfer failed or was cancelled.</summary>
    void OnTransferFailed(string fileName, string reason);

    /// <summary>
    /// An offer was declined without asking – other files are being received or asked about, or it is larger than
    /// <see cref="TransferFiles.MaxFileSize"/> (<paramref name="tooLarge"/>). Without it the customer sent a file and the
    /// supporter never heard of it.
    /// </summary>
    void OnIncomingRefused(string fileName, long size, bool tooLarge);
}

/// <summary>
/// The supporter's side of file transfers (docs/protocol.md §5, threat T14) – the same rules as the agent and the
/// browser viewer: incoming files only after the supporter agreed, names sanitized, chunks in order and within the
/// announced size, SHA-256 verified, the final name only after verification, nothing overwritten or opened. An upload
/// stops when the customer's side cancels it (also after accepting); <see cref="Reset"/> ends everything in progress
/// when the keys are gone.
/// </summary>
/// <remarks>
/// <see cref="HandleAsync"/> is called for file payloads one at a time, in order; the confirmation question runs in the
/// background so it never holds up other payloads.
/// </remarks>
public sealed class FileTransfers(Func<SessionPayload, CancellationToken, Task<bool>> send, IFileTransferUi ui, TimeProvider? timeProvider = null) : IDisposable
{
    internal const int MaxConcurrentIncoming = 3;

    /// <summary>The customer said no or did not answer: nothing more to explain.</summary>
    private const string Declined = "";
    internal static readonly TimeSpan DecisionTimeout = TransferFiles.DecisionTimeout;
    internal static readonly TimeSpan QuestionTimeout = TransferFiles.QuestionTimeout;

    private readonly TimeProvider _timeProvider = timeProvider ?? TimeProvider.System;
    private readonly ConcurrentDictionary<string, Incoming> _incoming = new(StringComparer.Ordinal);
    /// <summary>Offers to the customer: <c>null</c> once accepted, otherwise why not (<see cref="Declined"/>, or a reason to show).</summary>
    private readonly ConcurrentDictionary<string, TaskCompletionSource<string?>> _decisions = new(StringComparer.Ordinal);
    private readonly ConcurrentDictionary<string, Upload> _uploads = new(StringComparer.Ordinal);
    private readonly ConcurrentDictionary<string, Question> _asking = new(StringComparer.Ordinal);

    /// <summary>
    /// Guards the move of an offer from <see cref="_asking"/> to <see cref="_incoming"/> against withdrawals and duplicate
    /// offers: a <c>FileCancel</c> or a reset finds the offer in exactly one of the two.
    /// </summary>
    private readonly Lock _gate = new();
    private int _generation;

    /// <summary>Handles a file payload from the agent.</summary>
    public async Task HandleAsync(SessionPayload payload, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(payload);

        switch (payload.BodyCase)
        {
            case SessionPayload.BodyOneofCase.FileOffer:
                _ = OfferInBackgroundAsync(payload.FileOffer, cancellationToken);
                break;
            case SessionPayload.BodyOneofCase.FileChunk:
                await OnChunkAsync(payload.FileChunk, cancellationToken).ConfigureAwait(false);
                break;
            case SessionPayload.BodyOneofCase.FileComplete:
                await OnCompleteAsync(payload.FileComplete, cancellationToken).ConfigureAwait(false);
                break;
            case SessionPayload.BodyOneofCase.FileAck:
                if (_uploads.TryGetValue(payload.FileAck.TransferId, out var acknowledged))
                {
                    acknowledged.Acknowledge(payload.FileAck.Received);
                    if (payload.FileAck.Saved)
                    {
                        acknowledged.MarkSaved();
                    }
                }

                break;
            case SessionPayload.BodyOneofCase.FileDecision:
                if (_decisions.TryRemove(payload.FileDecision.TransferId, out var decision))
                {
                    decision.TrySetResult(payload.FileDecision.Accepted ? null : Declined);
                }

                break;
            case SessionPayload.BodyOneofCase.FileCancel:
                bool asked, started;
                Question? withdrawn;
                Incoming? cancelled;
                lock (_gate)
                {
                    asked = _asking.TryRemove(payload.FileCancel.TransferId, out withdrawn);
                    started = _incoming.TryRemove(payload.FileCancel.TransferId, out cancelled);
                }

                if (asked)
                {
                    withdrawn!.Withdraw(); // closes the question: the customer's side no longer offers this file
                }

                if (started)
                {
                    cancelled!.Discard();
                    ui.OnTransferFailed(cancelled.FileName, CancelReason(payload.FileCancel.Reason));
                }

                if (_decisions.TryRemove(payload.FileCancel.TransferId, out var waiting))
                {
                    waiting.TrySetResult(string.IsNullOrEmpty(payload.FileCancel.Reason) ? Declined : CancelReason(payload.FileCancel.Reason)); // accepted, but e.g. the disk is full
                }

                // The customer's side gave up on a file it accepted (storage, checksum …): stop sending it.
                if (_uploads.TryGetValue(payload.FileCancel.TransferId, out var upload))
                {
                    upload.Cancel(CancelReason(payload.FileCancel.Reason));
                }

                break;
            default:
                break;
        }
    }

    /// <summary>
    /// Offers a local file to the customer and sends it if they accept within two minutes. Returns <c>true</c> if the
    /// file was sent completely.
    /// </summary>
    public async Task<bool> SendFileAsync(string path, CancellationToken cancellationToken)
    {
        ArgumentException.ThrowIfNullOrEmpty(path);

        var info = new FileInfo(path);
        if (!info.Exists || info.Length > TransferFiles.MaxFileSize)
        {
            return false;
        }

        var name = TransferFiles.SanitizeFileName(info.Name);
        var transferId = Guid.NewGuid().ToString("N");
        var decision = new TaskCompletionSource<string?>(TaskCreationOptions.RunContinuationsAsynchronously);
        _decisions[transferId] = decision;
        try
        {
            if (!await send(new SessionPayload { FileOffer = new FileOffer { TransferId = transferId, Name = name, Size = (ulong)info.Length } }, cancellationToken).ConfigureAwait(false))
            {
                return false;
            }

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
                ui.OnTransferFailed(name, refusal);
            }

            return refusal is null && await StreamFileAsync(transferId, name, info, cancellationToken).ConfigureAwait(false);
        }
        finally
        {
            _decisions.TryRemove(transferId, out _);
        }
    }

    /// <summary>
    /// The keys of the session are gone (the agent reconnected, or any other state change): transfers in progress
    /// cannot continue. Partly received files are deleted and reported, open questions count as declined, uploads stop.
    /// Call it in order with <see cref="HandleAsync"/>, so payloads that arrived before the reset are handled first.
    /// </summary>
    public void Reset(string reason = "connection")
    {
        Interlocked.Increment(ref _generation);
        foreach (var transfer in TakeAll())
        {
            transfer.Discard();
            ui.OnTransferFailed(transfer.FileName, reason);
        }

        foreach (var key in _decisions.Keys.ToList())
        {
            if (_decisions.TryRemove(key, out var decision))
            {
                decision.TrySetResult(Declined);
            }
        }

        foreach (var upload in _uploads.Values)
        {
            upload.Cancel(reason);
        }
    }

    /// <summary>Deletes partly received files (session over or window closed).</summary>
    public void Dispose()
    {
        foreach (var transfer in TakeAll())
        {
            transfer.Discard();
        }

        foreach (var decision in _decisions.Values)
        {
            decision.TrySetResult(Declined);
        }

        foreach (var upload in _uploads.Values)
        {
            upload.Cancel("cancelled");
        }
    }

    private async Task<bool> StreamFileAsync(string transferId, string name, FileInfo info, CancellationToken cancellationToken)
    {
        using var upload = new Upload(cancellationToken);
        _uploads[transferId] = upload;
        try
        {
            return await StreamChunksAsync(transferId, name, info, upload).ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (upload.Reason is { } reason && !cancellationToken.IsCancellationRequested)
        {
            ui.OnTransferFailed(name, reason);
            if (reason == Upload.TimeoutReason)
            {
                // The customer's side is still there but stopped acknowledging: tell it, so it drops the partial file.
                await send(new SessionPayload { FileCancel = new FileCancel { TransferId = transferId, Reason = reason } }, cancellationToken).ConfigureAwait(false);
            }

            return false;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            // The local file vanished or became unreadable after the customer accepted: tell both sides, so the
            // customer's side does not wait for the rest.
            ui.OnTransferFailed(name, "io");
            await send(new SessionPayload { FileCancel = new FileCancel { TransferId = transferId, Reason = "io" } }, cancellationToken).ConfigureAwait(false);
            return false;
        }
        finally
        {
            _uploads.TryRemove(transferId, out _);
        }
    }

    private async Task<bool> StreamChunksAsync(string transferId, string name, FileInfo info, Upload upload)
    {
        var cancellationToken = upload.Token;
        using var hash = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
        var buffer = new byte[TransferFiles.ChunkSize];
        // Shared for writing too: a log file another program still writes can be sent (FileShare.Read refused it).
        var stream = new FileStream(info.FullName, FileMode.Open, FileAccess.Read, TransferFiles.ReadShare, TransferFiles.ChunkSize, useAsync: true);
        await using (stream.ConfigureAwait(false))
        {
            // Exactly the size announced in the offer: a file that grows meanwhile is cut there, one that shrinks
            // fails (the customer's side would reject the incomplete file anyway).
            long offset = 0;
            while (offset < info.Length)
            {
                // Flow control: at most AckWindow ahead of what the customer's side stored.
                await upload.WaitForWindowAsync(offset, _timeProvider).ConfigureAwait(false);
                var wanted = (int)Math.Min(buffer.Length, info.Length - offset);
                var read = await stream.ReadAsync(buffer.AsMemory(0, wanted), cancellationToken).ConfigureAwait(false);
                if (read == 0)
                {
                    ui.OnTransferFailed(name, "io"); // the file became shorter meanwhile
                    await send(new SessionPayload { FileCancel = new FileCancel { TransferId = transferId, Reason = "io" } }, cancellationToken).ConfigureAwait(false);
                    return false;
                }

                hash.AppendData(buffer, 0, read);
                var chunk = new FileChunk { TransferId = transferId, Offset = (ulong)offset, Data = ByteString.CopyFrom(buffer, 0, read) };
                if (!await send(new SessionPayload { FileChunk = chunk }, cancellationToken).ConfigureAwait(false))
                {
                    return false;
                }

                offset += read;
                ui.OnProgress(name, offset, info.Length);
            }
        }

        cancellationToken.ThrowIfCancellationRequested(); // cancelled during the last chunk: no FileComplete
        if (!await send(new SessionPayload
        {
            FileComplete = new FileComplete { TransferId = transferId, Sha256 = ByteString.CopyFrom(hash.GetHashAndReset()) },
        }, cancellationToken).ConfigureAwait(false))
        {
            return false;
        }

        // Sent is not saved: the customer's side may still fail the checksum or have nowhere to put the file.
        await upload.WaitForSavedAsync(_timeProvider).ConfigureAwait(false);
        return true;
    }

    private async Task OfferInBackgroundAsync(FileOffer offer, CancellationToken cancellationToken)
    {
        try
        {
            await OnOfferAsync(offer, cancellationToken).ConfigureAwait(false);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or OperationCanceledException or ObjectDisposedException)
        {
            ui.OnTransferFailed(TransferFiles.SanitizeFileName(offer.Name), "io");
        }
    }

    private async Task OnOfferAsync(FileOffer offer, CancellationToken cancellationToken)
    {
        var name = TransferFiles.SanitizeFileName(offer.Name);
        using var question = new Question();
        bool admitted, refused = false;
        lock (_gate)
        {
            // Open questions and running transfers are limited together: a flood of offers must not open a flood of
            // dialogs, and the same transfer is asked about only once.
            var wellFormed = TransferFiles.IsValidTransferId(offer.TransferId) && !_incoming.ContainsKey(offer.TransferId)
                && !_asking.ContainsKey(offer.TransferId);
            admitted = wellFormed && offer.Size <= TransferFiles.MaxFileSize && _incoming.Count + _asking.Count < MaxConcurrentIncoming
                && _asking.TryAdd(offer.TransferId, question);
            refused = wellFormed && !admitted;
        }

        if (refused)
        {
            ui.OnIncomingRefused(name, offer.Size > long.MaxValue ? long.MaxValue : (long)offer.Size, tooLarge: offer.Size > TransferFiles.MaxFileSize);
        }

        if (!admitted)
        {
            await send(new SessionPayload { FileDecision = new FileDecision { TransferId = offer.TransferId, Accepted = false } }, cancellationToken).ConfigureAwait(false);
            return;
        }

        try
        {
            var generation = Volatile.Read(ref _generation);

            // The agent stops waiting after DecisionTimeout without a word: close the question a little earlier, so a late
            // "accept" cannot create a file that never arrives (and hold one of the few slots). A FileCancel closes it too.
            using var expiry = new CancellationTokenSource(QuestionTimeout, _timeProvider);
            using var asking = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken, expiry.Token, question.Withdrawn);
            var accepted = await ui.ConfirmIncomingAsync(name, (long)offer.Size, asking.Token).ConfigureAwait(false);
            if (generation != Volatile.Read(ref _generation))
            {
                // The keys were reset while the supporter decided: the agent no longer waits for this answer.
                ui.OnTransferFailed(name, "connection");
                return;
            }

            bool withdrawn, timedOut = false;
            string? failure = null;
            lock (_gate)
            {
                // Still ours only if no FileCancel took it meanwhile; the file is created in the same step, so a later
                // cancel finds it in _incoming.
                withdrawn = !_asking.TryRemove(KeyValuePair.Create(offer.TransferId, question));
                if (!withdrawn && expiry.IsCancellationRequested)
                {
                    accepted = false; // an answer after the agent gave up does not count
                    timedOut = true;
                }

                if (!withdrawn && accepted)
                {
                    failure = TryCreateIncoming(offer, name);
                }
            }

            if (withdrawn)
            {
                ui.OnTransferFailed(name, "cancelled");
                return;
            }

            if (timedOut)
            {
                ui.OnTransferFailed(name, "timeout");
            }
            else if (failure is not null)
            {
                // The agent hears at once that and why nothing can be sent.
                ui.OnTransferFailed(name, failure);
                await send(new SessionPayload { FileCancel = new FileCancel { TransferId = offer.TransferId, Reason = failure } }, cancellationToken).ConfigureAwait(false);
                return;
            }

            await send(new SessionPayload { FileDecision = new FileDecision { TransferId = offer.TransferId, Accepted = accepted } }, cancellationToken).ConfigureAwait(false);
        }
        finally
        {
            lock (_gate)
            {
                _asking.TryRemove(KeyValuePair.Create(offer.TransferId, question)); // the dialog threw (e.g. the window closed)
            }
        }
    }

    /// <summary>Removes every open question (they close) and every running incoming transfer, which are returned.</summary>
    private List<Incoming> TakeAll()
    {
        var questions = new List<Question>();
        var transfers = new List<Incoming>();
        lock (_gate)
        {
            foreach (var key in _asking.Keys.ToList())
            {
                if (_asking.TryRemove(key, out var question))
                {
                    questions.Add(question);
                }
            }

            foreach (var key in _incoming.Keys.ToList())
            {
                if (_incoming.TryRemove(key, out var transfer))
                {
                    transfers.Add(transfer);
                }
            }
        }

        questions.ForEach(q => q.Withdraw());
        return transfers;
    }

    /// <summary>Opens the temporary file; <c>null</c>, or why it cannot be stored.</summary>
    private string? TryCreateIncoming(FileOffer offer, string name)
    {
        var directory = ui.DownloadDirectory;
        try
        {
            var stream = TransferFiles.CreatePart(directory, name, (long)offer.Size);
            _incoming[offer.TransferId] = new Incoming(name, (long)offer.Size, stream.Name, stream, directory);
            return null;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            return TransferFiles.FailureReason(ex, directory, (long)offer.Size);
        }
    }

    private async Task OnChunkAsync(FileChunk chunk, CancellationToken cancellationToken)
    {
        if (!_incoming.TryGetValue(chunk.TransferId, out var transfer))
        {
            return;
        }

        if ((long)chunk.Offset != transfer.Received || chunk.Data.Length > TransferFiles.ChunkSize || transfer.Received + chunk.Data.Length > transfer.Size)
        {
            await FailAsync(chunk.TransferId, transfer, "invalid_chunk", cancellationToken).ConfigureAwait(false);
            return;
        }

        try
        {
            await transfer.WriteAsync(chunk.Data.Memory, cancellationToken).ConfigureAwait(false);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            await FailAsync(chunk.TransferId, transfer, TransferFiles.FailureReason(ex, transfer.Directory, chunk.Data.Length), cancellationToken).ConfigureAwait(false);
            return;
        }

        ui.OnProgress(transfer.FileName, transfer.Received, transfer.Size);
        // Stored: the customer's side may send more (flow control).
        await send(new SessionPayload { FileAck = new FileAck { TransferId = chunk.TransferId, Received = (ulong)transfer.Received } }, cancellationToken).ConfigureAwait(false);
    }

    private async Task OnCompleteAsync(FileComplete complete, CancellationToken cancellationToken)
    {
        if (!_incoming.TryRemove(complete.TransferId, out var transfer))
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
            // Disk full on the last flush: the customer's side must not report the file as sent.
            transfer.Discard();
            ui.OnTransferFailed(transfer.FileName, "io");
            await send(new SessionPayload { FileCancel = new FileCancel { TransferId = complete.TransferId, Reason = "io" } }, cancellationToken).ConfigureAwait(false);
            return;
        }

        if (transfer.Received != transfer.Size || !CryptographicOperations.FixedTimeEquals(digest, complete.Sha256.Span))
        {
            transfer.Discard();
            ui.OnTransferFailed(transfer.FileName, "checksum");
            await send(new SessionPayload { FileCancel = new FileCancel { TransferId = complete.TransferId, Reason = "checksum" } }, cancellationToken).ConfigureAwait(false);
            return;
        }

        try
        {
            TransferFiles.MarkAsFromInternet(transfer.PartPath); // before it gets its name: never there without the mark
            var finalPath = TransferFiles.UniquePath(transfer.Directory, transfer.FileName);
            File.Move(transfer.PartPath, finalPath);
            transfer.Dispose();
            ui.OnFileReceived(finalPath);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            transfer.Discard();
            ui.OnTransferFailed(transfer.FileName, "io");
            await send(new SessionPayload { FileCancel = new FileCancel { TransferId = complete.TransferId, Reason = "io" } }, cancellationToken).ConfigureAwait(false);
            return;
        }

        await send(new SessionPayload
        {
            FileAck = new FileAck { TransferId = complete.TransferId, Received = (ulong)transfer.Size, Saved = true },
        }, cancellationToken).ConfigureAwait(false);
    }

    /// <summary>The peer's reason when it is a plain token (it is shown to the supporter), otherwise "cancelled".</summary>
    internal static string CancelReason(string? reason) =>
        reason is { Length: > 0 and <= 32 } && reason.All(c => char.IsAsciiLetterOrDigit(c) || c == '_') ? reason : "cancelled";

    private async Task FailAsync(string transferId, Incoming transfer, string reason, CancellationToken cancellationToken)
    {
        _incoming.TryRemove(transferId, out _);
        transfer.Discard();
        ui.OnTransferFailed(transfer.FileName, reason);
        await send(new SessionPayload { FileCancel = new FileCancel { TransferId = transferId, Reason = reason } }, cancellationToken).ConfigureAwait(false);
    }

    /// <summary>
    /// An upload that the customer's side can stop (FileCancel) or that ends with the keys; it sends ahead of the
    /// customer's acknowledgments by at most <see cref="TransferFiles.AckWindow"/>.
    /// </summary>
    private sealed class Upload(CancellationToken sessionToken) : IDisposable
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
                    // the upload just finished
                }
            }
        }

        /// <summary>The customer's side stored <paramref name="received"/> bytes (acknowledgments only move forward).</summary>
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
        public async Task WaitForWindowAsync(long offset, TimeProvider timeProvider)
        {
            while (offset - Interlocked.Read(ref _acknowledged) >= TransferFiles.AckWindow)
            {
                var progress = Volatile.Read(ref _progress);
                if (offset - Interlocked.Read(ref _acknowledged) < TransferFiles.AckWindow)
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

    /// <summary>An open question to the supporter; <see cref="Withdraw"/> closes it (FileCancel, reset).</summary>
    private sealed class Question : IDisposable
    {
        private readonly CancellationTokenSource _withdrawn = new();

        public CancellationToken Withdrawn => _withdrawn.Token;

        public void Withdraw()
        {
            try
            {
                _withdrawn.Cancel();
            }
            catch (ObjectDisposedException)
            {
                // The question ended at the same moment: nothing left to close.
            }
        }

        public void Dispose() => _withdrawn.Dispose();
    }

    private sealed class Incoming(string fileName, long size, string partPath, FileStream stream, string directory) : IDisposable
    {
        private readonly IncrementalHash _hash = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);

        public string FileName { get; } = fileName;

        public long Size { get; } = size;

        public string PartPath { get; } = partPath;

        public string Directory { get; } = directory;

        public long Received { get; private set; }

        /// <summary>Called from the ordered payload loop only.</summary>
        public async Task WriteAsync(ReadOnlyMemory<byte> data, CancellationToken cancellationToken)
        {
            await stream.WriteAsync(data, cancellationToken).ConfigureAwait(false);
            _hash.AppendData(data.Span);
            Received += data.Length;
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
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                // best effort; the .mkits-part file is harmless
            }
        }
    }
}
