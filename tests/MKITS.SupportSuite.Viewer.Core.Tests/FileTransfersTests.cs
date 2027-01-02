// SPDX-License-Identifier: AGPL-3.0-only
// Copyright (C) MK-ITSolutions and contributors

using System.Collections.Concurrent;
using System.Security.Cryptography;
using Google.Protobuf;
using MKITS.SupportSuite.Common.Files;
using MKITS.SupportSuite.Common.Protocol.V0;
using MKITS.SupportSuite.Viewer.Core.Files;

namespace MKITS.SupportSuite.Viewer.Core.Tests;

public sealed class FileTransfersTests : IDisposable
{
    private static readonly TimeSpan Timeout = TimeSpan.FromSeconds(10);

    private readonly string _directory = Path.Combine(Path.GetTempPath(), $"mkits-viewer-files-{Guid.NewGuid():N}");
    private readonly BlockingCollection<SessionPayload> _sent = new();
    private readonly ConcurrentQueue<FileAck> _acks = new(); // kept apart: the other tests look at what else is sent
    private readonly FakeUi _ui;
    private readonly FileTransfers _files;

    public FileTransfersTests()
    {
        _ui = new FakeUi(_directory);
        _files = new FileTransfers(async (payload, cancellationToken) =>
        {
            if (payload.BodyCase == SessionPayload.BodyOneofCase.FileAck)
            {
                _acks.Enqueue(payload.FileAck);
            }
            else
            {
                _sent.Add(payload, cancellationToken);
            }

            // The customer's side confirms every file it received completely (FileAck{saved}).
            if (payload.BodyCase == SessionPayload.BodyOneofCase.FileComplete)
            {
                await _files!.HandleAsync(Saved(payload.FileComplete.TransferId), cancellationToken); // assigned before anything is sent
            }

            return true;
        }, _ui);
    }

    public void Dispose()
    {
        _files.Dispose();
        _sent.Dispose();
        if (Directory.Exists(_directory))
        {
            Directory.Delete(_directory, recursive: true);
        }
    }

    [Fact]
    public async Task Incoming_Accepted_IsVerifiedAndSavedUnderASafeName()
    {
        var content = RandomNumberGenerator.GetBytes(150_000);
        await OfferAsync("t1", "../../evil:name.txt", content.Length);
        Assert.True(Next().FileDecision.Accepted);
        Assert.Equal("evil_name.txt", Assert.Single(_ui.Confirmed));

        await SendChunksAsync("t1", content);
        await _files.HandleAsync(new SessionPayload { FileComplete = new FileComplete { TransferId = "t1", Sha256 = ByteString.CopyFrom(SHA256.HashData(content)) } }, CancellationToken.None);

        var path = Assert.Single(_ui.Received);
        Assert.Equal(Path.Combine(_directory, "evil_name.txt"), path);
        Assert.Equal(content, await File.ReadAllBytesAsync(path));
        Assert.Empty(Directory.GetFiles(_directory, "*" + TransferFiles.PartSuffix));
        // The customer's side learns that the file arrived intact.
        var saved = _acks.Last();
        Assert.True(saved.Saved);
        Assert.Equal(("t1", (ulong)content.Length), (saved.TransferId, saved.Received));
    }

    [Fact]
    public async Task Incoming_FolderWithTheSameName_FileGetsANewName()
    {
        Directory.CreateDirectory(Path.Combine(_directory, "report.pdf"));
        var content = new byte[] { 1, 2, 3 };
        await OfferAsync("t1", "report.pdf", content.Length);
        Next();

        await SendChunksAsync("t1", content);
        await _files.HandleAsync(new SessionPayload { FileComplete = new FileComplete { TransferId = "t1", Sha256 = ByteString.CopyFrom(SHA256.HashData(content)) } }, CancellationToken.None);

        Assert.Equal(Path.Combine(_directory, "report (1).pdf"), Assert.Single(_ui.Received));
        Assert.Empty(_ui.Failed);
    }

    [Fact]
    public async Task Incoming_WrongChecksum_IsDeleted_AndCancelled()
    {
        var content = RandomNumberGenerator.GetBytes(1000);
        await OfferAsync("t2", "a.bin", content.Length);
        Next();

        await SendChunksAsync("t2", content);
        await _files.HandleAsync(new SessionPayload { FileComplete = new FileComplete { TransferId = "t2", Sha256 = ByteString.CopyFrom(new byte[32]) } }, CancellationToken.None);

        Assert.Equal("checksum", Next().FileCancel.Reason);
        Assert.Equal(("a.bin", "checksum"), Assert.Single(_ui.Failed));
        Assert.Empty(Directory.GetFiles(_directory));
        Assert.DoesNotContain(_acks, a => a.Saved);
    }

    [Fact]
    public async Task Incoming_ChunkOutOfOrderOrTooLarge_Cancels()
    {
        await OfferAsync("t3", "a.bin", 10);
        Next();

        await _files.HandleAsync(new SessionPayload { FileChunk = new FileChunk { TransferId = "t3", Offset = 5, Data = ByteString.CopyFrom(new byte[5]) } }, CancellationToken.None);

        Assert.Equal("invalid_chunk", Next().FileCancel.Reason);
        Assert.Empty(Directory.GetFiles(_directory));

        await OfferAsync("t4", "b.bin", 10);
        Next();
        await _files.HandleAsync(new SessionPayload { FileChunk = new FileChunk { TransferId = "t4", Offset = 0, Data = ByteString.CopyFrom(new byte[11]) } }, CancellationToken.None);
        Assert.Equal("invalid_chunk", Next().FileCancel.Reason);
    }

    [Theory]
    [InlineData("", 10L)]
    [InlineData("id with spaces", 10L)]
    [InlineData("ok", TransferFiles.MaxFileSize + 1)]
    public async Task Incoming_InvalidOffer_IsDeclinedWithoutAsking(string transferId, long size)
    {
        await OfferAsync(transferId, "a.bin", size);

        Assert.False(Next().FileDecision.Accepted);
        Assert.Empty(_ui.Confirmed);
        if (size > TransferFiles.MaxFileSize)
        {
            Assert.Equal(("a.bin", true), Assert.Single(_ui.Refused)); // the supporter hears of it
        }
        else
        {
            Assert.Empty(_ui.Refused); // malformed: ignored
        }
    }

    [Fact]
    public async Task Incoming_OfferBeyondTheLimit_IsDeclined_AndTheSupporterIsTold()
    {
        _ui.Pending = new TaskCompletionSource<bool>(); // the first questions stay open
        for (var i = 0; i < FileTransfers.MaxConcurrentIncoming; i++)
        {
            await OfferAsync($"q{i}", $"q{i}.bin", 10);
        }

        await OfferAsync("more", "more.bin", 10);

        Assert.False(Next().FileDecision.Accepted);
        Assert.Equal(("more.bin", false), Assert.Single(_ui.Refused));
        Assert.Equal(FileTransfers.MaxConcurrentIncoming, _ui.Confirmed.Count);
        _files.Reset();
    }

    [Fact]
    public async Task Incoming_NoAnswerInTime_ClosesTheQuestion_AndWritesNothing()
    {
        // The agent stops waiting after the decision timeout without a word: the supporter's question closes then.
        using var files = new FileTransfers((payload, cancellationToken) =>
        {
            _sent.Add(payload, cancellationToken);
            return Task.FromResult(true);
        }, _ui, new TimesOutAtOnce(FileTransfers.QuestionTimeout));
        _ui.Pending = new TaskCompletionSource<bool>();
        _ui.ClosesOnCancel = true;

        await files.HandleAsync(new SessionPayload { FileOffer = new FileOffer { TransferId = "late", Name = "a.bin", Size = 10 } }, CancellationToken.None);

        Assert.False(Next().FileDecision.Accepted);
        Assert.Equal(("a.bin", "timeout"), Assert.Single(_ui.Failed));
        Assert.False(Directory.Exists(_directory) && Directory.GetFiles(_directory).Length > 0);
    }

    [Fact]
    public async Task Incoming_CustomerWithdrawsTheOffer_ClosesTheQuestion_AndWritesNothing()
    {
        _ui.Pending = new TaskCompletionSource<bool>();
        _ui.ClosesOnCancel = true;
        await OfferAsync("w1", "a.bin", 10);

        await _files.HandleAsync(new SessionPayload { FileCancel = new FileCancel { TransferId = "w1", Reason = "cancelled" } }, CancellationToken.None);

        for (var i = 0; i < 200 && _ui.Failed.IsEmpty; i++)
        {
            await Task.Delay(10);
        }

        Assert.Equal(("a.bin", "cancelled"), Assert.Single(_ui.Failed));
        Assert.False(_sent.TryTake(out _, TimeSpan.FromMilliseconds(100))); // no decision for a withdrawn offer
        Assert.False(Directory.Exists(_directory) && Directory.GetFiles(_directory).Length > 0);
    }

    [Fact]
    public async Task Incoming_SameOfferTwiceWhileAsking_IsAskedOnlyOnce()
    {
        _ui.Pending = new TaskCompletionSource<bool>();
        await OfferAsync("d1", "a.bin", 10);
        await OfferAsync("d1", "a.bin", 10);

        Assert.False(Next().FileDecision.Accepted);
        Assert.Single(_ui.Confirmed);
        _files.Reset();
    }

    [Fact]
    public async Task Incoming_DownloadFolderNotWritable_IsDeclinedAtOnce()
    {
        Directory.CreateDirectory(Path.GetDirectoryName(_directory)!);
        await File.WriteAllTextAsync(_directory, "a file where the folder should be");
        try
        {
            await OfferAsync("t6", "a.bin", 10);

            Assert.Equal(("t6", "io"), Next().FileCancel is var cancel ? (cancel.TransferId, cancel.Reason) : default);
            Assert.Equal(("a.bin", "io"), Assert.Single(_ui.Failed));
        }
        finally
        {
            File.Delete(_directory);
        }
    }

    [Fact]
    public async Task Incoming_Declined_WritesNothing()
    {
        _ui.Accept = false;
        await OfferAsync("t5", "a.bin", 10);

        Assert.False(Next().FileDecision.Accepted);
        await _files.HandleAsync(new SessionPayload { FileChunk = new FileChunk { TransferId = "t5", Offset = 0, Data = ByteString.CopyFrom(new byte[10]) } }, CancellationToken.None);
        Assert.False(Directory.Exists(_directory) && Directory.GetFiles(_directory).Length > 0);
    }

    [Fact]
    public async Task Outgoing_SentOnlyAfterTheCustomerAccepted_WithChecksum()
    {
        Directory.CreateDirectory(_directory);
        var path = Path.Combine(_directory, "report.pdf");
        var content = RandomNumberGenerator.GetBytes(TransferFiles.SmallChunkSize + 10);
        await File.WriteAllBytesAsync(path, content);

        var sending = _files.SendFileAsync(path, CancellationToken.None);
        var offer = Next().FileOffer;
        Assert.Equal("report.pdf", offer.Name);
        Assert.Equal((ulong)content.Length, offer.Size);
        Assert.False(sending.IsCompleted);

        await _files.HandleAsync(new SessionPayload { FileDecision = new FileDecision { TransferId = offer.TransferId, Accepted = true } }, CancellationToken.None);
        Assert.True(await sending.WaitAsync(Timeout));

        var first = Next().FileChunk;
        var second = Next().FileChunk;
        Assert.Equal(0ul, first.Offset);
        Assert.Equal((ulong)TransferFiles.SmallChunkSize, second.Offset);
        Assert.Equal(content, first.Data.Concat(second.Data).ToArray());
        Assert.Equal(SHA256.HashData(content), Next().FileComplete.Sha256.ToByteArray());
    }

    [Fact]
    public async Task Outgoing_FileAnotherProgramStillWrites_IsSentUpToItsAnnouncedSize()
    {
        Directory.CreateDirectory(_directory);
        var path = Path.Combine(_directory, "app.log");
        byte[] written = [1, 2, 3];
        byte[] later = [4, 5];
        var writer = new FileStream(path, FileMode.Create, FileAccess.Write, FileShare.ReadWrite);
        await using (writer)
        {
            await writer.WriteAsync(written);
            await writer.FlushAsync();

            var sending = _files.SendFileAsync(path, CancellationToken.None);
            var offer = Next().FileOffer;
            Assert.Equal(3ul, offer.Size);
            await writer.WriteAsync(later); // the program logs on
            await writer.FlushAsync();
            await _files.HandleAsync(new SessionPayload { FileDecision = new FileDecision { TransferId = offer.TransferId, Accepted = true } }, CancellationToken.None);

            Assert.True(await sending.WaitAsync(Timeout));
            Assert.Equal(written, Next().FileChunk.Data.ToByteArray());
            Assert.Equal(SHA256.HashData(written), Next().FileComplete.Sha256.ToByteArray());
            Assert.Empty(_ui.Failed);
        }
    }

    [Fact]
    public async Task Outgoing_FileGoneAfterTheCustomerAccepted_FailsWithIo_AndTellsTheCustomer()
    {
        Directory.CreateDirectory(_directory);
        var path = Path.Combine(_directory, "gone.txt");
        await File.WriteAllTextAsync(path, "soon gone");

        var sending = _files.SendFileAsync(path, CancellationToken.None);
        var offer = Next().FileOffer;
        File.Delete(path); // removed while the customer decided
        await _files.HandleAsync(new SessionPayload { FileDecision = new FileDecision { TransferId = offer.TransferId, Accepted = true } }, CancellationToken.None);

        Assert.False(await sending.WaitAsync(Timeout));
        Assert.Equal(("gone.txt", "io"), Assert.Single(_ui.Failed));
        Assert.Equal("io", Next().FileCancel.Reason);
    }

    [Fact]
    public async Task Outgoing_Declined_SendsNoContent()
    {
        Directory.CreateDirectory(_directory);
        var path = Path.Combine(_directory, "a.txt");
        await File.WriteAllTextAsync(path, "secret");

        var sending = _files.SendFileAsync(path, CancellationToken.None);
        var offer = Next().FileOffer;
        await _files.HandleAsync(new SessionPayload { FileDecision = new FileDecision { TransferId = offer.TransferId, Accepted = false } }, CancellationToken.None);

        Assert.False(await sending.WaitAsync(Timeout));
        Assert.Empty(_sent);
    }

    [Fact]
    public async Task Incoming_CancelledByTheCustomer_ReportsTheirReason_AndDeletesThePart()
    {
        await OfferAsync("t6", "a.bin", 10);
        Next();
        await _files.HandleAsync(new SessionPayload { FileChunk = new FileChunk { TransferId = "t6", Offset = 0, Data = ByteString.CopyFrom(new byte[4]) } }, CancellationToken.None);

        await _files.HandleAsync(new SessionPayload { FileCancel = new FileCancel { TransferId = "t6", Reason = "checksum" } }, CancellationToken.None);

        Assert.Equal(("a.bin", "checksum"), Assert.Single(_ui.Failed));
        Assert.Empty(Directory.GetFiles(_directory));
    }

    [Theory]
    [InlineData("invalid_chunk", "invalid_chunk")]
    [InlineData("", "cancelled")]
    [InlineData("<script>", "cancelled")]
    [InlineData("a very long reason that nobody should display here", "cancelled")]
    public void CancelReason_OnlyPlainTokens(string reason, string expected) =>
        Assert.Equal(expected, FileTransfers.CancelReason(reason));

    [Fact]
    public async Task Incoming_ShortChecksum_IsAChecksumFailure()
    {
        await OfferAsync("t7", "a.bin", 3);
        Next();
        await _files.HandleAsync(new SessionPayload { FileChunk = new FileChunk { TransferId = "t7", Offset = 0, Data = ByteString.CopyFrom(new byte[3]) } }, CancellationToken.None);

        await _files.HandleAsync(new SessionPayload { FileComplete = new FileComplete { TransferId = "t7", Sha256 = ByteString.CopyFrom(new byte[5]) } }, CancellationToken.None);

        Assert.Equal("checksum", Next().FileCancel.Reason);
    }

    [Fact]
    public async Task Outgoing_CancelledByTheCustomerAfterAccepting_Stops()
    {
        Directory.CreateDirectory(_directory);
        var path = Path.Combine(_directory, "big.bin");
        await File.WriteAllBytesAsync(path, new byte[TransferFiles.ChunkSize * 4]);
        var sent = new ConcurrentQueue<SessionPayload>();
        FileTransfers? receiver = null;
        async Task<bool> Send(SessionPayload payload, CancellationToken cancellationToken)
        {
            sent.Enqueue(payload);
            // The customer's storage fails as soon as the first chunk arrives.
            if (payload.FileChunk is { Offset: 0 } chunk)
            {
                await receiver!.HandleAsync(new SessionPayload { FileCancel = new FileCancel { TransferId = chunk.TransferId, Reason = "io" } }, cancellationToken);
            }

            return true;
        }

        using var transfers = new FileTransfers(Send, _ui);
        receiver = transfers;

        var sending = transfers.SendFileAsync(path, CancellationToken.None);
        var offer = sent.Single().FileOffer;
        await transfers.HandleAsync(new SessionPayload { FileDecision = new FileDecision { TransferId = offer.TransferId, Accepted = true } }, CancellationToken.None);

        Assert.False(await sending.WaitAsync(Timeout));
        Assert.Single(sent, p => p.BodyCase == SessionPayload.BodyOneofCase.FileChunk);
        Assert.DoesNotContain(sent, p => p.BodyCase == SessionPayload.BodyOneofCase.FileComplete);
        Assert.Equal(("big.bin", "io"), Assert.Single(_ui.Failed));
    }

    [Fact]
    public async Task Outgoing_CustomerCannotSaveTheFile_Fails()
    {
        Directory.CreateDirectory(_directory);
        var path = Path.Combine(_directory, "setup.exe");
        await File.WriteAllBytesAsync(path, [1, 2, 3]);
        var sent = new ConcurrentQueue<SessionPayload>();
        FileTransfers? receiver = null;
        async Task<bool> Send(SessionPayload payload, CancellationToken cancellationToken)
        {
            sent.Enqueue(payload);
            // Sent completely, but the customer's disk filled up on the last write.
            if (payload.FileComplete is { } complete)
            {
                await receiver!.HandleAsync(new SessionPayload { FileCancel = new FileCancel { TransferId = complete.TransferId, Reason = "io" } }, cancellationToken);
            }

            return true;
        }

        using var transfers = new FileTransfers(Send, _ui);
        receiver = transfers;

        var sending = transfers.SendFileAsync(path, CancellationToken.None);
        var offer = sent.Single().FileOffer;
        await transfers.HandleAsync(new SessionPayload { FileDecision = new FileDecision { TransferId = offer.TransferId, Accepted = true } }, CancellationToken.None);

        Assert.False(await sending.WaitAsync(Timeout));
        Assert.Equal(("setup.exe", "io"), Assert.Single(_ui.Failed));
    }

    [Fact]
    public async Task Outgoing_CustomerNeverConfirms_CountsAsSentAfterTheSaveTimeout()
    {
        Directory.CreateDirectory(_directory);
        var path = Path.Combine(_directory, "a.txt");
        await File.WriteAllTextAsync(path, "x");
        var sent = new ConcurrentQueue<SessionPayload>();
        // A customer's side before protocol 0.8: no FileAck{saved}.
        using var transfers = new FileTransfers((payload, _) =>
        {
            sent.Enqueue(payload);
            return Task.FromResult(true);
        }, _ui, new TimesOutAtOnce(TransferFiles.SaveTimeout));

        var sending = transfers.SendFileAsync(path, CancellationToken.None);
        var offer = sent.Single().FileOffer;
        await transfers.HandleAsync(new SessionPayload { FileDecision = new FileDecision { TransferId = offer.TransferId, Accepted = true } }, CancellationToken.None);

        Assert.True(await sending.WaitAsync(Timeout));
        Assert.Contains(sent, p => p.BodyCase == SessionPayload.BodyOneofCase.FileComplete);
        Assert.Empty(_ui.Failed);
    }

    [Fact]
    public async Task Reset_EndsTransfersInProgress()
    {
        await OfferAsync("t8", "log.txt", 10);
        Next();
        await _files.HandleAsync(new SessionPayload { FileChunk = new FileChunk { TransferId = "t8", Offset = 0, Data = ByteString.CopyFrom(new byte[4]) } }, CancellationToken.None);
        var path = Path.Combine(_directory, "a.txt");
        await File.WriteAllTextAsync(path, "x");
        var sending = _files.SendFileAsync(path, CancellationToken.None);
        Assert.Equal(SessionPayload.BodyOneofCase.FileOffer, Next().BodyCase);

        _files.Reset();

        Assert.False(await sending.WaitAsync(Timeout));
        Assert.Equal(("log.txt", "connection"), Assert.Single(_ui.Failed));
        Assert.Empty(Directory.GetFiles(_directory, "*" + TransferFiles.PartSuffix));
        // a late completion for the dropped transfer is ignored
        await _files.HandleAsync(new SessionPayload { FileComplete = new FileComplete { TransferId = "t8", Sha256 = ByteString.CopyFrom(new byte[32]) } }, CancellationToken.None);
        Assert.Empty(_ui.Received);
        Assert.Empty(_sent);
    }

    [Fact]
    public async Task Incoming_DecidedAfterAReset_IsNotAnswered()
    {
        _ui.Pending = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
        await OfferAsync("t9", "a.txt", 1);
        for (var i = 0; i < 500 && _ui.Confirmed.IsEmpty; i++)
        {
            await Task.Delay(10);
        }

        _files.Reset();
        _ui.Pending.SetResult(true);
        for (var i = 0; i < 500 && _ui.Failed.IsEmpty; i++)
        {
            await Task.Delay(10);
        }

        Assert.Equal(("a.txt", "connection"), Assert.Single(_ui.Failed));
        Assert.Empty(_sent);
        Assert.False(Directory.Exists(_directory) && Directory.EnumerateFiles(_directory).Any());
    }

    [Fact]
    public async Task Incoming_StoredChunks_AreAcknowledged()
    {
        await OfferAsync("t10", "a.bin", 10);
        Next();
        await _files.HandleAsync(new SessionPayload { FileChunk = new FileChunk { TransferId = "t10", Offset = 0, Data = ByteString.CopyFrom(new byte[4]) } }, CancellationToken.None);
        await _files.HandleAsync(new SessionPayload { FileChunk = new FileChunk { TransferId = "t10", Offset = 4, Data = ByteString.CopyFrom(new byte[6]) } }, CancellationToken.None);

        Assert.Equal([4UL, 10UL], _acks.Select(a => a.Received));
        Assert.All(_acks, a => Assert.Equal("t10", a.TransferId));
    }

    [Fact]
    public async Task Outgoing_KeepsAtMostTheWindowUnacknowledged()
    {
        Directory.CreateDirectory(_directory);
        var path = Path.Combine(_directory, "big.bin");
        const int windowChunks = 4; // at the start; later it follows the link (AdaptiveWindowTests)
        await File.WriteAllBytesAsync(path, new byte[(windowChunks + 2) * TransferFiles.SmallChunkSize]);

        var sending = _files.SendFileAsync(path, CancellationToken.None);
        var transferId = Next().FileOffer.TransferId;
        await _files.HandleAsync(new SessionPayload { FileDecision = new FileDecision { TransferId = transferId, Accepted = true } }, CancellationToken.None);

        for (var i = 0; i < windowChunks; i++)
        {
            Assert.Equal(SessionPayload.BodyOneofCase.FileChunk, Next().BodyCase);
        }

        Assert.False(_sent.TryTake(out _, TimeSpan.FromMilliseconds(100))); // the window is full: waits for the customer
        await AckAsync(transferId, TransferFiles.SmallChunkSize); // one chunk stored: one more may go
        Assert.Equal(SessionPayload.BodyOneofCase.FileChunk, Next().BodyCase);
        Assert.False(_sent.TryTake(out _, TimeSpan.FromMilliseconds(100)));

        await AckAsync(transferId, (windowChunks + 2) * TransferFiles.SmallChunkSize);
        Assert.True(await sending.WaitAsync(Timeout));
        Assert.Equal(SessionPayload.BodyOneofCase.FileChunk, Next().BodyCase);
        Assert.Equal(SessionPayload.BodyOneofCase.FileComplete, Next().BodyCase);
    }

    private static SessionPayload Saved(string transferId) =>
        new() { FileAck = new FileAck { TransferId = transferId, Saved = true } };

    private Task AckAsync(string transferId, long received) =>
        _files.HandleAsync(new SessionPayload { FileAck = new FileAck { TransferId = transferId, Received = (ulong)received } }, CancellationToken.None);

    private async Task OfferAsync(string transferId, string name, long size)
    {
        await _files.HandleAsync(new SessionPayload { FileOffer = new FileOffer { TransferId = transferId, Name = name, Size = (ulong)size } }, CancellationToken.None);
    }

    private async Task SendChunksAsync(string transferId, byte[] content)
    {
        for (var offset = 0; offset < content.Length; offset += TransferFiles.ChunkSize)
        {
            var length = Math.Min(TransferFiles.ChunkSize, content.Length - offset);
            await _files.HandleAsync(new SessionPayload
            {
                FileChunk = new FileChunk { TransferId = transferId, Offset = (ulong)offset, Data = ByteString.CopyFrom(content, offset, length) },
            }, CancellationToken.None);
        }
    }

    /// <summary>The next payload the transfers sent (decisions come from a background task).</summary>
    private SessionPayload Next()
    {
        Assert.True(_sent.TryTake(out var payload, Timeout), "nothing was sent");
        return payload;
    }

    /// <summary>Timers of the given length fire at once; every other timer never fires.</summary>
    private sealed class TimesOutAtOnce(TimeSpan which) : TimeProvider
    {
        public override ITimer CreateTimer(TimerCallback callback, object? state, TimeSpan dueTime, TimeSpan period)
        {
            if (dueTime == which)
            {
                _ = Task.Run(() => callback(state));
            }

            return new NeverTimer();
        }

        private sealed class NeverTimer : ITimer
        {
            public bool Change(TimeSpan dueTime, TimeSpan period) => true;

            public void Dispose()
            {
            }

            public ValueTask DisposeAsync() => ValueTask.CompletedTask;
        }
    }

    private sealed class FakeUi(string directory) : IFileTransferUi
    {
        public bool Accept { get; set; } = true;

        /// <summary>When set, the question stays open until the test answers it.</summary>
        public TaskCompletionSource<bool>? Pending { get; set; }

        public ConcurrentQueue<string> Confirmed { get; } = new();

        public ConcurrentQueue<string> Received { get; } = new();

        public ConcurrentQueue<(string Name, string Reason)> Failed { get; } = new();

        public string DownloadDirectory => directory;

        /// <summary>Like the real dialog: a cancelled question closes and counts as "no".</summary>
        public bool ClosesOnCancel { get; set; }

        public Task<bool> ConfirmIncomingAsync(string fileName, long size, CancellationToken cancellationToken)
        {
            Confirmed.Enqueue(fileName);
            if (ClosesOnCancel && Pending is { } pending)
            {
                cancellationToken.Register(() => pending.TrySetResult(false));
            }

            return Pending?.Task ?? Task.FromResult(Accept);
        }

        public void OnProgress(string fileName, long done, long total)
        {
        }

        public void OnFileReceived(string path) => Received.Enqueue(path);

        public void OnTransferFailed(string fileName, string reason) => Failed.Enqueue((fileName, reason));

        public ConcurrentQueue<(string Name, bool TooLarge)> Refused { get; } = new();

        public void OnIncomingRefused(string fileName, long size, bool tooLarge) => Refused.Enqueue((fileName, tooLarge));
    }
}
