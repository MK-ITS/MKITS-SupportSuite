// SPDX-License-Identifier: AGPL-3.0-only
// Copyright (C) MK-ITSolutions and contributors

using System.Collections.Concurrent;
using System.Security.Cryptography;
using Google.Protobuf;
using MKITS.SupportSuite.Agent.Core.Features;
using MKITS.SupportSuite.Agent.Core.Sessions;
using MKITS.SupportSuite.Common.Files;
using MKITS.SupportSuite.Common.Protocol.V0;

namespace MKITS.SupportSuite.Agent.Core.Tests;

[Collection(CustomerQuestionsGroup.Name)]
public sealed class FileTransferTests : IDisposable
{
    private readonly string _directory = Path.Combine(Path.GetTempPath(), $"mkits-ft-{Guid.NewGuid():N}");
    private readonly RecordingContext _context = new();
    private readonly FakeUi _ui;
    private readonly FileTransferHandler _handler;

    public FileTransferTests()
    {
        _ui = new FakeUi(_directory);
        _handler = new FileTransferHandler(_ui);
        // The viewer confirms every file it received completely (FileAck{saved}).
        _context.AfterSend = (viewerId, payload) => payload.BodyCase == SessionPayload.BodyOneofCase.FileComplete
            ? _handler.HandleAsync(_context, viewerId!, Saved(payload.FileComplete.TransferId), CancellationToken.None)
            : Task.CompletedTask;
    }

    public void Dispose()
    {
        if (Directory.Exists(_directory))
        {
            Directory.Delete(_directory, recursive: true);
        }
    }

    [Theory]
    [InlineData("report.pdf", "report.pdf")]
    [InlineData("../../etc/passwd", "passwd")]
    [InlineData(@"C:\Windows\System32\evil.dll", "evil.dll")]
    [InlineData("CON", "_CON")]
    [InlineData("com1.txt", "_com1.txt")]
    [InlineData("CON .txt", "_CON .txt")]
    [InlineData("COM\u00B9.log", "_COM\u00B9.log")]
    [InlineData("conin$", "_conin$")]
    [InlineData("a<b>c:d\"e|f?g*h", "a_b_c_d_e_f_g_h")]
    [InlineData("name. . .", "name")]
    [InlineData("", "file")]
    [InlineData("...", "file")]
    [InlineData("tab\there", "tab_here")]
    [InlineData("invoice\u202Efdp.exe", "invoice_fdp.exe")] // right-to-left override: would show as "invoiceexe.pdf"
    [InlineData("a\u2066b\u200Fc", "a_b_c")]
    [InlineData("a\U000E0001b.txt", "a_b.txt")] // a format character outside the BMP (two UTF-16 units)
    [InlineData("\U0001F600.txt", "\U0001F600.txt")] // an emoji stays
    public void SanitizeFileName_RemovesDangerousParts(string input, string expected)
    {
        Assert.Equal(expected, FileTransferHandler.SanitizeFileName(input));
    }

    [Fact]
    public void SanitizeFileName_LimitsLength_KeepsExtension()
    {
        var name = FileTransferHandler.SanitizeFileName(new string('a', 300) + ".txt");

        Assert.Equal(200, name.Length);
        Assert.EndsWith(".txt", name, StringComparison.Ordinal);
    }

    [Theory]
    [InlineData("\u6587", 100, ".pdf", 65)] // 3 bytes each: Linux file systems count bytes, not characters
    [InlineData("\U0001F600", 100, ".txt", 49)] // 4 bytes, two UTF-16 units: never cut in half
    [InlineData("\u6587", 100, "", 66)]
    public void SanitizeFileName_LimitsTheBytes(string character, int count, string extension, int kept)
    {
        var name = FileTransferHandler.SanitizeFileName(string.Concat(Enumerable.Repeat(character, count)) + extension);

        Assert.Equal(string.Concat(Enumerable.Repeat(character, kept)) + extension, name);
    }

    [Fact]
    public async Task Receive_LongNameInAnotherScript_IsStored()
    {
        await OfferAsync("t1", new string('\u6587', 150) + ".txt", 3);
        await SendContentAsync("t1", [1, 2, 3]);
        await _handler.HandleAsync(_context, "v1", new SessionPayload { FileComplete = new FileComplete { TransferId = "t1", Sha256 = ByteString.CopyFrom(SHA256.HashData([1, 2, 3])) } }, CancellationToken.None);

        Assert.Equal([1, 2, 3], await File.ReadAllBytesAsync(Assert.Single(_ui.Received)));
    }

    [Fact]
    public async Task Send_ViewerCannotStoreTheFile_SaysWhy()
    {
        Directory.CreateDirectory(_directory);
        var path = Path.Combine(_directory, "image.iso");
        await File.WriteAllTextAsync(path, "x");
        _context.AfterSend = (viewerId, payload) => payload.BodyCase == SessionPayload.BodyOneofCase.FileOffer
            ? _handler.HandleAsync(_context, viewerId!, new SessionPayload { FileCancel = new FileCancel { TransferId = payload.FileOffer.TransferId, Reason = "disk_full" } }, CancellationToken.None)
            : Task.CompletedTask;

        Assert.False(await _handler.SendFileAsync(_context, null, path, CancellationToken.None));

        Assert.Equal(("image.iso", "disk_full"), Assert.Single(_ui.Failures));
    }

    [Fact]
    public async Task Receive_Accepted_WritesVerifiedFile_WithoutOverwriting()
    {
        Directory.CreateDirectory(_directory);
        await File.WriteAllTextAsync(Path.Combine(_directory, "notes.txt"), "existing");
        var content = RandomNumberGenerator.GetBytes(150_000);

        await OfferAsync("t1", "notes.txt", content.Length);
        Assert.True(Decision("t1"));
        await SendContentAsync("t1", content);
        await CompleteAsync("t1", SHA256.HashData(content));

        var received = Assert.Single(_ui.Received);
        Assert.Equal(Path.Combine(_directory, "notes (1).txt"), received);
        Assert.Equal(content, await File.ReadAllBytesAsync(received));
        Assert.Equal("existing", await File.ReadAllTextAsync(Path.Combine(_directory, "notes.txt")));
        Assert.Empty(Directory.GetFiles(_directory, "*.mkits-part"));
        // The viewer learns that the file arrived intact.
        var saved = _context.Sent.Last().Payload;
        Assert.Equal(SessionPayload.BodyOneofCase.FileAck, saved.BodyCase);
        Assert.True(saved.FileAck.Saved);
        Assert.Equal(("t1", (ulong)content.Length), (saved.FileAck.TransferId, saved.FileAck.Received));
    }

    [Fact]
    public async Task Receive_FolderWithTheSameName_FileGetsANewName()
    {
        Directory.CreateDirectory(Path.Combine(_directory, "report.pdf"));
        var content = new byte[] { 1, 2, 3 };

        await OfferAsync("t1", "report.pdf", content.Length);
        await SendContentAsync("t1", content);
        await CompleteAsync("t1", SHA256.HashData(content));

        Assert.Equal(Path.Combine(_directory, "report (1).pdf"), Assert.Single(_ui.Received));
        Assert.Empty(_ui.Failures);
    }

    [Fact]
    public async Task Receive_Declined_WritesNothing()
    {
        _ui.Accept = false;

        await OfferAsync("t1", "x.bin", 10);

        Assert.False(Decision("t1"));
        Assert.False(Directory.Exists(_directory) && Directory.EnumerateFileSystemEntries(_directory).Any());
    }

    [Fact]
    public async Task Receive_WrongChecksum_DiscardsFile()
    {
        var content = new byte[1000];
        await OfferAsync("t1", "x.bin", content.Length);
        await SendContentAsync("t1", content);
        await CompleteAsync("t1", new byte[32]);

        Assert.Empty(_ui.Received);
        Assert.Contains(("x.bin", "checksum"), _ui.Failures);
        Assert.Empty(Directory.GetFiles(_directory));
        Assert.Contains(_context.Sent, s => s.Payload.BodyCase == SessionPayload.BodyOneofCase.FileCancel);
        Assert.DoesNotContain(_context.Sent, s => s.Payload.BodyCase == SessionPayload.BodyOneofCase.FileAck && s.Payload.FileAck.Saved);
    }

    [Fact]
    public async Task Receive_ChunkOutOfOrderOrTooBig_Cancels()
    {
        await OfferAsync("t1", "x.bin", 100);
        await _handler.HandleAsync(_context, "v1", new SessionPayload { FileChunk = new FileChunk { TransferId = "t1", Offset = 50, Data = ByteString.CopyFrom(new byte[10]) } }, CancellationToken.None);

        Assert.Contains(("x.bin", "invalid_chunk"), _ui.Failures);
        Assert.Empty(Directory.GetFiles(_directory));

        await OfferAsync("t2", "y.bin", 10);
        await _handler.HandleAsync(_context, "v1", new SessionPayload { FileChunk = new FileChunk { TransferId = "t2", Offset = 0, Data = ByteString.CopyFrom(new byte[11]) } }, CancellationToken.None);
        Assert.Contains(("y.bin", "invalid_chunk"), _ui.Failures);
    }

    [Fact]
    public async Task Receive_TooLarge_IsRefusedWithoutAsking()
    {
        await OfferAsync("t1", "huge.iso", FileTransferHandler.MaxFileSize + 1);

        Assert.False(Decision("t1"));
        Assert.Equal(0, _ui.Questions);
    }

    [Fact]
    public async Task Receive_ViewerLeavesWhileTheCustomerDecides_LaterAcceptCreatesNoFile()
    {
        _ui.Pending = new TaskCompletionSource<bool>();
        await _handler.HandleAsync(_context, "v1", new SessionPayload { FileOffer = new FileOffer { TransferId = "t1", Name = "x.bin", Size = 100 } }, CancellationToken.None);

        _handler.OnViewerGone("v1");
        _ui.Pending.SetResult(true);
        await WaitForFailureAsync("x.bin", "cancelled");

        Assert.True(_ui.QuestionToken.IsCancellationRequested); // the question disappears
        Assert.DoesNotContain(_context.Sent, s => s.Payload.BodyCase == SessionPayload.BodyOneofCase.FileDecision);
        Assert.False(Directory.Exists(_directory) && Directory.EnumerateFileSystemEntries(_directory).Any());
        await WaitForQuestionsClosedAsync();
    }

    [Fact]
    public async Task Receive_QuestionCannotBeShown_DeclinesAtOnce()
    {
        _ui.Pending = new TaskCompletionSource<bool>();
        _ui.Pending.SetException(new InvalidOperationException("no window"));

        await _handler.HandleAsync(_context, "v1", new SessionPayload { FileOffer = new FileOffer { TransferId = "t1", Name = "x.bin", Size = 100 } }, CancellationToken.None);

        for (var i = 0; i < 200 && _context.Sent.IsEmpty; i++)
        {
            await Task.Delay(10);
        }

        Assert.False(Assert.Single(_context.Sent).Payload.FileDecision.Accepted);
    }

    [Fact]
    public async Task Receive_ViewerWithdrawsTheOffer_LaterAcceptCreatesNoFile()
    {
        _ui.Pending = new TaskCompletionSource<bool>();
        await _handler.HandleAsync(_context, "v1", new SessionPayload { FileOffer = new FileOffer { TransferId = "t1", Name = "x.bin", Size = 100 } }, CancellationToken.None);

        await _handler.HandleAsync(_context, "v1", new SessionPayload { FileCancel = new FileCancel { TransferId = "t1", Reason = "cancelled" } }, CancellationToken.None);
        _ui.Pending.SetResult(true);
        await WaitForFailureAsync("x.bin", "cancelled");

        Assert.True(_ui.QuestionToken.IsCancellationRequested); // the question disappears
        Assert.DoesNotContain(_context.Sent, s => s.Payload.BodyCase == SessionPayload.BodyOneofCase.FileDecision);
        Assert.False(Directory.Exists(_directory) && Directory.EnumerateFileSystemEntries(_directory).Any());
        await WaitForQuestionsClosedAsync();
    }

    [Fact]
    public async Task Receive_NoAnswerInTime_GivesUp_AndFreesTheSlot()
    {
        // The viewer stops waiting after DecisionTimeout without a word; the agent stops asking a little earlier.
        var handler = new FileTransferHandler(_ui, new TimesOutAtOnce(FileTransferHandler.QuestionTimeout));
        _ui.Pending = new TaskCompletionSource<bool>();
        for (var i = 0; i < FileTransferHandler.MaxConcurrentIncoming; i++)
        {
            await handler.HandleAsync(_context, "v1", new SessionPayload { FileOffer = new FileOffer { TransferId = $"t{i}", Name = "x.bin", Size = 100 } }, CancellationToken.None);
        }

        for (var i = 0; i < 200 && _ui.Failures.Count(f => f.Reason == "timeout") < FileTransferHandler.MaxConcurrentIncoming; i++)
        {
            await Task.Delay(10);
        }

        _ui.Pending.SetResult(true); // the customer answers the stale dialogs after all
        Assert.Equal(FileTransferHandler.MaxConcurrentIncoming, _ui.Failures.Count(f => f.Reason == "timeout"));
        Assert.DoesNotContain(_context.Sent, s => s.Payload.BodyCase == SessionPayload.BodyOneofCase.FileDecision);

        // The slots are free again: a new offer is asked about and accepted.
        _ui.Pending = null;
        await handler.HandleAsync(_context, "v1", new SessionPayload { FileOffer = new FileOffer { TransferId = "fresh", Name = "y.bin", Size = 10 } }, CancellationToken.None);
        await WaitForDecisionAsync("fresh");
        Assert.True(Decision("fresh"));
        Assert.Single(Directory.GetFiles(_directory));
        handler.OnViewerGone("v1");
        await WaitForQuestionsClosedAsync();
    }

    [Fact]
    public async Task Receive_OpenQuestionsCountTowardTheLimit()
    {
        _ui.Pending = new TaskCompletionSource<bool>();
        for (var i = 0; i < FileTransferHandler.MaxConcurrentIncoming; i++)
        {
            await _handler.HandleAsync(_context, "v1", new SessionPayload { FileOffer = new FileOffer { TransferId = $"t{i}", Name = "x.bin", Size = 100 } }, CancellationToken.None);
        }

        await _handler.HandleAsync(_context, "v2", new SessionPayload { FileOffer = new FileOffer { TransferId = "one-too-many", Name = "y.bin", Size = 10 } }, CancellationToken.None);

        // Not "declined": the customer was not asked about this one.
        var refusal = await WaitForAsync(SessionPayload.BodyOneofCase.FileCancel);
        Assert.Equal(("one-too-many", FileTransferHandler.BusyReason), (refusal.FileCancel.TransferId, refusal.FileCancel.Reason));
        Assert.Equal(FileTransferHandler.MaxConcurrentIncoming, _ui.Questions);
        _handler.OnViewerGone("v1");
        await WaitForQuestionsClosedAsync();
    }

    [Fact]
    public async Task Receive_TheQuestionNamesTheSupporter()
    {
        _context.DisplayNames["v1"] = "Sam Supporter";
        _ui.Accept = false;
        await OfferAsync("t1", "x.bin", 10);

        Assert.Equal("Sam Supporter", _ui.Supporter);
    }

    [Fact]
    public async Task Receive_SameOfferTwiceWhileAsking_IsAskedOnlyOnce()
    {
        _ui.Pending = new TaskCompletionSource<bool>();
        await _handler.HandleAsync(_context, "v1", new SessionPayload { FileOffer = new FileOffer { TransferId = "t1", Name = "x.bin", Size = 10 } }, CancellationToken.None);

        await OfferAsync("t1", "x.bin", 10);

        Assert.False(Decision("t1"));
        Assert.Equal(1, _ui.Questions);
        _handler.OnViewerGone("v1");
        await WaitForQuestionsClosedAsync();
    }

    [Fact]
    public async Task Receive_DownloadFolderNotWritable_RefusesAtOnce()
    {
        Directory.CreateDirectory(Path.GetDirectoryName(_directory)!);
        await File.WriteAllTextAsync(_directory, "a file where the folder should be");
        try
        {
            await OfferAsync("t1", "x.bin", 10);

            var answer = Assert.Single(_context.Sent).Payload; // instead of a decision: the viewer can say why
            Assert.Equal(("t1", "io"), (answer.FileCancel.TransferId, answer.FileCancel.Reason));
            Assert.Contains(("x.bin", "io"), _ui.Failures);
        }
        finally
        {
            File.Delete(_directory);
        }
    }

    [Fact]
    public async Task ViewerGone_DiscardsPartialFiles()
    {
        await OfferAsync("t1", "x.bin", 100);
        await SendContentAsync("t1", new byte[50]);

        _handler.OnViewerGone("v1");

        Assert.Empty(Directory.GetFiles(_directory));
    }

    [Fact]
    public async Task Send_WaitsForDecision_ThenStreamsChunksAndChecksum()
    {
        Directory.CreateDirectory(_directory);
        var path = Path.Combine(_directory, "log.txt");
        var content = RandomNumberGenerator.GetBytes(TransferFiles.SmallChunkSize + 10);
        await File.WriteAllBytesAsync(path, content);

        var sending = _handler.SendFileAsync(_context, "v1", path, CancellationToken.None);
        var offer = await WaitForAsync(SessionPayload.BodyOneofCase.FileOffer);
        Assert.Equal("log.txt", offer.FileOffer.Name);
        Assert.Equal((ulong)content.Length, offer.FileOffer.Size);

        await _handler.HandleAsync(_context, "v1", new SessionPayload { FileDecision = new FileDecision { TransferId = offer.FileOffer.TransferId, Accepted = true } }, CancellationToken.None);
        Assert.True(await sending);

        var chunks = _context.Sent.Where(s => s.Payload.BodyCase == SessionPayload.BodyOneofCase.FileChunk).Select(s => s.Payload.FileChunk).ToList();
        Assert.Equal(2, chunks.Count);
        Assert.Equal(content, chunks.SelectMany(c => c.Data.ToByteArray()).ToArray());
        var complete = _context.Sent.Single(s => s.Payload.BodyCase == SessionPayload.BodyOneofCase.FileComplete).Payload.FileComplete;
        Assert.Equal(SHA256.HashData(content), complete.Sha256.ToByteArray());
    }

    [Theory]
    [InlineData("x/../../evil")]
    [InlineData("..\\..\\x")]
    [InlineData("a b")]
    public async Task Receive_TransferIdWithPathCharacters_IsRefused(string transferId)
    {
        await OfferAsync(transferId, "x.bin", 10);

        Assert.False(Decision(transferId));
        Assert.Equal(0, _ui.Questions);
    }

    [Fact]
    public async Task Send_ToAllViewers_OnlyAcceptingViewersGetTheContent()
    {
        Directory.CreateDirectory(_directory);
        var path = Path.Combine(_directory, "a.txt");
        await File.WriteAllTextAsync(path, "content");
        _context.Viewers.Add("v2");

        var sending = _handler.SendFileAsync(_context, null, path, CancellationToken.None);
        var offer = await WaitForAsync(SessionPayload.BodyOneofCase.FileOffer);
        var transferId = offer.FileOffer.TransferId;
        Assert.Equal(2, _context.Sent.Count(s => s.Payload.BodyCase == SessionPayload.BodyOneofCase.FileOffer));

        // v2 cannot answer for v1.
        await _handler.HandleAsync(_context, "v2", new SessionPayload { FileDecision = new FileDecision { TransferId = transferId, Accepted = false } }, CancellationToken.None);
        await _handler.HandleAsync(_context, "v1", new SessionPayload { FileDecision = new FileDecision { TransferId = transferId, Accepted = true } }, CancellationToken.None);

        Assert.True(await sending);
        Assert.All(_context.Sent.Where(s => s.Payload.BodyCase is SessionPayload.BodyOneofCase.FileChunk or SessionPayload.BodyOneofCase.FileComplete),
            s => Assert.Equal("v1", s.ViewerId));
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task Send_ToAllViewers_OneDoesNotAnswer_TheOtherGetsTheFileAtOnce(bool laterFails)
    {
        Directory.CreateDirectory(_directory);
        var path = Path.Combine(_directory, "a.txt");
        await File.WriteAllTextAsync(path, "content");
        _context.Viewers.Add("v2");

        var sending = _handler.SendFileAsync(_context, null, path, CancellationToken.None);
        var transferId = (await WaitForAsync(SessionPayload.BodyOneofCase.FileOffer)).FileOffer.TransferId;
        await _handler.HandleAsync(_context, "v2", new SessionPayload { FileDecision = new FileDecision { TransferId = transferId, Accepted = true } }, CancellationToken.None);
        await WaitForAsync(SessionPayload.BodyOneofCase.FileComplete); // v1 is asked first and has not answered
        Assert.False(sending.IsCompleted);

        if (laterFails)
        {
            await _handler.HandleAsync(_context, "v1", new SessionPayload { FileCancel = new FileCancel { TransferId = transferId, Reason = "disk_full" } }, CancellationToken.None);
        }
        else
        {
            _handler.OnViewerGone("v1");
        }

        Assert.True(await sending);
        Assert.Empty(_ui.Failures); // "failed" and "sent" for the same file would only confuse the customer
    }

    [Fact]
    public async Task Send_FileOverTheLimit_TellsTheUserWhyAndOffersNothing()
    {
        if (OperatingSystem.IsWindows())
        {
            return; // needs a sparse file larger than the limit: NTFS would reserve the full 4 GB on the runner's disk
        }

        Directory.CreateDirectory(_directory);
        var path = Path.Combine(_directory, "huge.iso");
        using (var stream = new FileStream(path, FileMode.Create, FileAccess.Write))
        {
            stream.SetLength(FileTransferHandler.MaxFileSize + 1);
        }

        Assert.False(await _handler.SendFileAsync(_context, "v1", path, CancellationToken.None));
        Assert.Contains(("huge.iso", "too_large"), _ui.Failures);
        Assert.Empty(_context.Sent);
    }

    [Fact]
    public async Task Send_ViewerWithoutFilesPermission_OffersNothingAndDoesNotWait()
    {
        Directory.CreateDirectory(_directory);
        var path = Path.Combine(_directory, "a.txt");
        await File.WriteAllTextAsync(path, "x");
        _context.Permissions = MKITS.SupportSuite.Common.Protocol.ViewerPermissions.View | MKITS.SupportSuite.Common.Protocol.ViewerPermissions.Control;

        Assert.False(FileTransferHandler.HasReceiver(_context));
        Assert.False(await _handler.SendFileAsync(_context, null, path, CancellationToken.None).WaitAsync(TimeSpan.FromSeconds(5)));
        Assert.False(await _handler.SendFileAsync(_context, "v1", path, CancellationToken.None).WaitAsync(TimeSpan.FromSeconds(5)));
        Assert.Empty(_context.Sent);
    }

    [Fact]
    public void HasReceiver_ViewerWithFilesPermission_IsTrue()
    {
        Assert.True(FileTransferHandler.HasReceiver(_context));
        _context.Viewers.Clear();
        Assert.False(FileTransferHandler.HasReceiver(_context));
    }

    [Fact]
    public async Task Send_Declined_SendsNoData()
    {
        Directory.CreateDirectory(_directory);
        var path = Path.Combine(_directory, "a.txt");
        await File.WriteAllTextAsync(path, "x");

        var sending = _handler.SendFileAsync(_context, "v1", path, CancellationToken.None);
        var offer = await WaitForAsync(SessionPayload.BodyOneofCase.FileOffer);
        await _handler.HandleAsync(_context, "v1", new SessionPayload { FileDecision = new FileDecision { TransferId = offer.FileOffer.TransferId, Accepted = false } }, CancellationToken.None);

        Assert.False(await sending);
        Assert.DoesNotContain(_context.Sent, s => s.Payload.BodyCase == SessionPayload.BodyOneofCase.FileChunk);
    }

    [Fact]
    public async Task Send_FileAnotherProgramStillWrites_IsSentUpToItsAnnouncedSize()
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

            var sending = _handler.SendFileAsync(_context, "v1", path, CancellationToken.None);
            var offer = await WaitForAsync(SessionPayload.BodyOneofCase.FileOffer);
            Assert.Equal(3ul, offer.FileOffer.Size);
            await writer.WriteAsync(later); // the program logs on
            await writer.FlushAsync();
            await _handler.HandleAsync(_context, "v1", new SessionPayload { FileDecision = new FileDecision { TransferId = offer.FileOffer.TransferId, Accepted = true } }, CancellationToken.None);

            Assert.True(await sending.WaitAsync(TimeSpan.FromSeconds(10)));
            var sent = _context.Sent.Where(s => s.Payload.BodyCase == SessionPayload.BodyOneofCase.FileChunk).SelectMany(s => s.Payload.FileChunk.Data).ToArray();
            Assert.Equal(written, sent);
            Assert.Empty(_ui.Failures);
        }
    }

    [Fact]
    public async Task Send_ViewerCannotSaveTheFile_Fails()
    {
        Directory.CreateDirectory(_directory);
        var path = Path.Combine(_directory, "setup.exe");
        await File.WriteAllBytesAsync(path, [1, 2, 3]);
        // Sent completely, but the viewer's disk filled up on the last write.
        _context.AfterSend = (viewerId, payload) => payload.BodyCase == SessionPayload.BodyOneofCase.FileComplete
            ? _handler.HandleAsync(_context, viewerId!, new SessionPayload { FileCancel = new FileCancel { TransferId = payload.FileComplete.TransferId, Reason = "io" } }, CancellationToken.None)
            : Task.CompletedTask;

        var sending = _handler.SendFileAsync(_context, "v1", path, CancellationToken.None);
        var offer = await WaitForAsync(SessionPayload.BodyOneofCase.FileOffer);
        await _handler.HandleAsync(_context, "v1", new SessionPayload { FileDecision = new FileDecision { TransferId = offer.FileOffer.TransferId, Accepted = true } }, CancellationToken.None);

        Assert.False(await sending.WaitAsync(TimeSpan.FromSeconds(10)));
        Assert.Contains(("setup.exe", "io"), _ui.Failures);
    }

    [Fact]
    public async Task Send_ViewerNeverConfirms_CountsAsSentAfterTheSaveTimeout()
    {
        var handler = new FileTransferHandler(_ui, new TimesOutAtOnce(TransferFiles.SaveTimeout));
        _context.AfterSend = null; // a viewer before protocol 0.8
        Directory.CreateDirectory(_directory);
        var path = Path.Combine(_directory, "a.txt");
        await File.WriteAllTextAsync(path, "x");

        var sending = handler.SendFileAsync(_context, "v1", path, CancellationToken.None);
        var offer = await WaitForAsync(SessionPayload.BodyOneofCase.FileOffer);
        await handler.HandleAsync(_context, "v1", new SessionPayload { FileDecision = new FileDecision { TransferId = offer.FileOffer.TransferId, Accepted = true } }, CancellationToken.None);

        Assert.True(await sending.WaitAsync(TimeSpan.FromSeconds(10)));
        Assert.Empty(_ui.Failures);
    }

    [Fact]
    public async Task Send_ViewerCancelsAfterAccepting_StopsStreaming()
    {
        Directory.CreateDirectory(_directory);
        var path = Path.Combine(_directory, "big.bin");
        await File.WriteAllBytesAsync(path, new byte[FileTransferHandler.ChunkSize * 4]);
        // The viewer's storage fails as soon as the first chunk arrives.
        _context.AfterSend = (viewerId, payload) => payload.BodyCase == SessionPayload.BodyOneofCase.FileChunk && payload.FileChunk.Offset == 0
            ? _handler.HandleAsync(_context, viewerId!, new SessionPayload { FileCancel = new FileCancel { TransferId = payload.FileChunk.TransferId, Reason = "io" } }, CancellationToken.None)
            : Task.CompletedTask;

        var sending = _handler.SendFileAsync(_context, "v1", path, CancellationToken.None);
        var offer = await WaitForAsync(SessionPayload.BodyOneofCase.FileOffer);
        await _handler.HandleAsync(_context, "v1", new SessionPayload { FileDecision = new FileDecision { TransferId = offer.FileOffer.TransferId, Accepted = true } }, CancellationToken.None);

        Assert.False(await sending);
        Assert.Single(_context.Sent, s => s.Payload.BodyCase == SessionPayload.BodyOneofCase.FileChunk);
        Assert.DoesNotContain(_context.Sent, s => s.Payload.BodyCase == SessionPayload.BodyOneofCase.FileComplete);
        Assert.Contains(("big.bin", "io"), _ui.Failures);
    }

    [Fact]
    public async Task Send_ViewerLeavesWhileDeciding_DoesNotWait()
    {
        Directory.CreateDirectory(_directory);
        var path = Path.Combine(_directory, "a.txt");
        await File.WriteAllTextAsync(path, "x");

        var sending = _handler.SendFileAsync(_context, "v1", path, CancellationToken.None);
        await WaitForAsync(SessionPayload.BodyOneofCase.FileOffer);
        _handler.OnViewerGone("v1");

        Assert.False(await sending.WaitAsync(TimeSpan.FromSeconds(5)));
        Assert.DoesNotContain(_context.Sent, s => s.Payload.BodyCase == SessionPayload.BodyOneofCase.FileChunk);
    }

    [Fact]
    public async Task Send_ViewerLeavesWhileStreaming_Stops()
    {
        Directory.CreateDirectory(_directory);
        var path = Path.Combine(_directory, "big.bin");
        await File.WriteAllBytesAsync(path, new byte[FileTransferHandler.ChunkSize * 4]);
        _context.AfterSend = (_, payload) =>
        {
            if (payload.BodyCase == SessionPayload.BodyOneofCase.FileChunk && payload.FileChunk.Offset == 0)
            {
                _handler.OnViewerGone("v1");
            }

            return Task.CompletedTask;
        };

        var sending = _handler.SendFileAsync(_context, "v1", path, CancellationToken.None);
        var offer = await WaitForAsync(SessionPayload.BodyOneofCase.FileOffer);
        await _handler.HandleAsync(_context, "v1", new SessionPayload { FileDecision = new FileDecision { TransferId = offer.FileOffer.TransferId, Accepted = true } }, CancellationToken.None);

        Assert.False(await sending);
        Assert.Single(_context.Sent, s => s.Payload.BodyCase == SessionPayload.BodyOneofCase.FileChunk);
        Assert.Contains(("big.bin", "connection"), _ui.Failures);
    }

    [Fact]
    public async Task Send_CancelForUnknownTransfer_IsIgnored()
    {
        await _handler.HandleAsync(_context, "v1", new SessionPayload { FileCancel = new FileCancel { TransferId = "nope", Reason = "io" } }, CancellationToken.None);

        Assert.Empty(_ui.Failures);
        Assert.Empty(_context.Sent);
    }

    private async Task OfferAsync(string transferId, string name, long size)
    {
        await _handler.HandleAsync(_context, "v1", new SessionPayload { FileOffer = new FileOffer { TransferId = transferId, Name = name, Size = (ulong)size } }, CancellationToken.None);
        await WaitForDecisionAsync(transferId);
    }

    private async Task SendContentAsync(string transferId, byte[] content)
    {
        for (var offset = 0; offset < content.Length; offset += FileTransferHandler.ChunkSize)
        {
            var length = Math.Min(FileTransferHandler.ChunkSize, content.Length - offset);
            await _handler.HandleAsync(_context, "v1", new SessionPayload
            {
                FileChunk = new FileChunk { TransferId = transferId, Offset = (ulong)offset, Data = ByteString.CopyFrom(content, offset, length) },
            }, CancellationToken.None);
        }
    }

    [Fact]
    public async Task Receive_StoredChunks_AreAcknowledged()
    {
        await OfferAsync("t9", "a.bin", 10);
        await ChunkAsync("t9", 0, new byte[4]);
        await ChunkAsync("t9", 4, new byte[6]);

        var acks = _context.Sent.Where(s => s.Payload.BodyCase == SessionPayload.BodyOneofCase.FileAck).Select(s => s.Payload.FileAck).ToList();
        Assert.Equal([4UL, 10UL], acks.Select(a => a.Received));
        Assert.All(acks, a => Assert.Equal("t9", a.TransferId));
        await CompleteAsync("t9", SHA256.HashData(new byte[10])); // closes the part file (Windows cannot delete open files)
    }

    [Fact]
    public async Task Send_KeepsAtMostTheWindowUnacknowledged()
    {
        Directory.CreateDirectory(_directory);
        var path = Path.Combine(_directory, "big.bin");
        const int windowChunks = 4; // at the start; later it follows the link (AdaptiveWindowTests)
        await File.WriteAllBytesAsync(path, new byte[(windowChunks + 2) * TransferFiles.SmallChunkSize]);

        var sending = _handler.SendFileAsync(_context, "v1", path, CancellationToken.None);
        var transferId = (await WaitForAsync(SessionPayload.BodyOneofCase.FileOffer)).FileOffer.TransferId;
        await _handler.HandleAsync(_context, "v1", new SessionPayload { FileDecision = new FileDecision { TransferId = transferId, Accepted = true } }, CancellationToken.None);

        await WaitForChunksAsync(windowChunks);
        await Task.Delay(100);
        Assert.Equal(windowChunks, Chunks()); // the window is full: waits for the viewer
        Assert.False(sending.IsCompleted);

        await AckAsync(transferId, TransferFiles.SmallChunkSize); // one chunk stored: one more may go
        await WaitForChunksAsync(windowChunks + 1);
        await Task.Delay(100);
        Assert.Equal(windowChunks + 1, Chunks());

        await AckAsync(transferId, (windowChunks + 2) * TransferFiles.SmallChunkSize);
        Assert.True(await sending.WaitAsync(TimeSpan.FromSeconds(10)));
        Assert.Equal(windowChunks + 2, Chunks());
    }

    [Fact]
    public async Task Send_ViewerStopsAcknowledging_TimesOut_AndCancels()
    {
        var handler = new FileTransferHandler(_ui, new TimesOutAtOnce(TransferFiles.AckTimeout));
        Directory.CreateDirectory(_directory);
        var path = Path.Combine(_directory, "big.bin");
        await File.WriteAllBytesAsync(path, new byte[TransferFiles.AckWindow + FileTransferHandler.ChunkSize]);

        var sending = handler.SendFileAsync(_context, "v1", path, CancellationToken.None);
        var transferId = (await WaitForAsync(SessionPayload.BodyOneofCase.FileOffer)).FileOffer.TransferId;
        await handler.HandleAsync(_context, "v1", new SessionPayload { FileDecision = new FileDecision { TransferId = transferId, Accepted = true } }, CancellationToken.None);

        Assert.False(await sending.WaitAsync(TimeSpan.FromSeconds(10)));
        Assert.Contains(("big.bin", "timeout"), _ui.Failures);
        Assert.Equal("timeout", (await WaitForAsync(SessionPayload.BodyOneofCase.FileCancel)).FileCancel.Reason);
        Assert.DoesNotContain(_context.Sent, s => s.Payload.BodyCase == SessionPayload.BodyOneofCase.FileComplete);
    }

    private Task ChunkAsync(string transferId, long offset, byte[] data) =>
        _handler.HandleAsync(_context, "v1", new SessionPayload { FileChunk = new FileChunk { TransferId = transferId, Offset = (ulong)offset, Data = ByteString.CopyFrom(data) } }, CancellationToken.None);

    private int Chunks() => _context.Sent.Count(s => s.Payload.BodyCase == SessionPayload.BodyOneofCase.FileChunk);

    private async Task WaitForChunksAsync(int count)
    {
        for (var i = 0; i < 500 && Chunks() < count; i++)
        {
            await Task.Delay(10);
        }
    }

    private Task AckAsync(string transferId, long received) =>
        _handler.HandleAsync(_context, "v1", new SessionPayload { FileAck = new FileAck { TransferId = transferId, Received = (ulong)received } }, CancellationToken.None);

    private static SessionPayload Saved(string transferId) =>
        new() { FileAck = new FileAck { TransferId = transferId, Saved = true } };

    private Task CompleteAsync(string transferId, byte[] sha256) =>
        _handler.HandleAsync(_context, "v1", new SessionPayload { FileComplete = new FileComplete { TransferId = transferId, Sha256 = ByteString.CopyFrom(sha256) } }, CancellationToken.None);

    private bool Decision(string transferId) =>
        _context.Sent.Single(s => s.Payload.BodyCase == SessionPayload.BodyOneofCase.FileDecision && s.Payload.FileDecision.TransferId == transferId).Payload.FileDecision.Accepted;

    /// <summary>The questions of a test are answered or given up: supporter input is no longer paused for later tests.</summary>
    private static async Task WaitForQuestionsClosedAsync()
    {
        for (var i = 0; i < 200 && CustomerQuestions.IsOpen; i++)
        {
            await Task.Delay(10);
        }

        Assert.False(CustomerQuestions.IsOpen);
    }

    private async Task WaitForFailureAsync(string name, string reason)
    {
        for (var i = 0; i < 200 && !_ui.Failures.Contains((name, reason)); i++)
        {
            await Task.Delay(10);
        }

        Assert.Contains((name, reason), _ui.Failures);
    }

    private async Task WaitForDecisionAsync(string transferId)
    {
        for (var i = 0; i < 200 && !_context.Sent.Any(s => s.Payload.BodyCase == SessionPayload.BodyOneofCase.FileDecision && s.Payload.FileDecision.TransferId == transferId); i++)
        {
            await Task.Delay(10);
        }
    }

    private async Task<SessionPayload> WaitForAsync(SessionPayload.BodyOneofCase bodyCase)
    {
        for (var i = 0; i < 200; i++)
        {
            var found = _context.Sent.FirstOrDefault(s => s.Payload.BodyCase == bodyCase);
            if (found.Payload is not null)
            {
                return found.Payload;
            }

            await Task.Delay(10);
        }

        throw new TimeoutException(bodyCase.ToString());
    }

    private sealed class FakeUi(string directory) : IFileTransferUi
    {
        private int _questions;

        public bool Accept { get; set; } = true;

        public int Questions => Volatile.Read(ref _questions);

        public List<string> Received { get; } = [];

        public ConcurrentQueue<(string Name, string Reason)> Failures { get; } = new();

        public string DownloadDirectory => directory;

        /// <summary>When set, questions wait for this answer (a dialog the customer has not answered yet).</summary>
        public TaskCompletionSource<bool>? Pending { get; set; }

        /// <summary>Canceled when the last question does not matter any more (the dialog closes).</summary>
        public CancellationToken QuestionToken { get; private set; }

        /// <summary>Who sends the file, as the last question said.</summary>
        public string? Supporter { get; private set; }

        public Task<bool> ConfirmIncomingAsync(string? supporter, string fileName, long size, CancellationToken cancellationToken)
        {
            Supporter = supporter;
            Interlocked.Increment(ref _questions);
            QuestionToken = cancellationToken;
            return Pending?.Task ?? Task.FromResult(Accept);
        }

        public void OnFileReceived(string path) => Received.Add(path);

        public void OnTransferFailed(string fileName, string reason) => Failures.Enqueue((fileName, reason));
    }

    /// <summary>Timers of the given length fire at once; every other timer never fires.</summary>
    private sealed class TimesOutAtOnce(TimeSpan which) : TimeProvider
    {
        public override ITimer CreateTimer(TimerCallback callback, object? state, TimeSpan dueTime, TimeSpan period) =>
            new Timer(dueTime == which ? () => callback(state) : null);

        private sealed class Timer : ITimer
        {
            public Timer(Action? fire)
            {
                if (fire is not null)
                {
                    _ = Task.Run(fire);
                }
            }

            public bool Change(TimeSpan dueTime, TimeSpan period) => true;

            public void Dispose()
            {
            }

            public ValueTask DisposeAsync() => ValueTask.CompletedTask;
        }
    }
}
