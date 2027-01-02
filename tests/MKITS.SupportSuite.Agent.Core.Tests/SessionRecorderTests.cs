// SPDX-License-Identifier: AGPL-3.0-only
// Copyright (C) MK-ITSolutions and contributors

using System.Security.Cryptography;
using Google.Protobuf;
using MKITS.SupportSuite.Agent.Core.Features;
using MKITS.SupportSuite.Agent.Core.Recording;
using MKITS.SupportSuite.Common.Crypto;
using MKITS.SupportSuite.Common.Protocol;
using MKITS.SupportSuite.Common.Protocol.V0;

namespace MKITS.SupportSuite.Agent.Core.Tests;

/// <summary>The agent's session recorder (ADR-0031): what it records, how it is sealed and sent.</summary>
public sealed class SessionRecorderTests : IDisposable
{
    private const string SessionId = "session-1";

    private readonly ECDiffieHellman _server = ECDiffieHellman.Create(ECCurve.NamedCurves.nistP256);
    private readonly List<Frame> _sent = [];
    private readonly ManualClock _clock = new();

    public void Dispose() => _server.Dispose();

    [Fact]
    public async Task Entries_AreSealedInOrder_WithTheHeaderFirst_AndEndWithAnEvent()
    {
        var recorder = Create();
        recorder.RecordEvent("viewer_joined", "Sam");
        recorder.RecordIncoming("Sam", new SessionPayload { ChatMessage = new ChatMessage { Author = "ignored", Text = "Hello" } });
        recorder.RecordOutgoing(new SessionPayload { ChatMessage = new ChatMessage { Author = "Sam", Text = "Hello", FromSupporter = true } }); // passed on to a colleague
        recorder.RecordOutgoing(new SessionPayload { ChatMessage = new ChatMessage { Author = "Customer", Text = "Hi" } });
        recorder.RecordIncoming("Sam", new SessionPayload { FileOffer = new FileOffer { Name = "setup.exe", Size = 42 } });
        recorder.RecordOutgoing(new SessionPayload { FileOffer = new FileOffer { TransferId = "t1", Name = "log.txt", Size = 7 } });
        recorder.RecordOutgoing(new SessionPayload { FileOffer = new FileOffer { TransferId = "t1", Name = "log.txt", Size = 7 } }); // the second supporter
        recorder.RecordIncoming("Sam", new SessionPayload { ShellOpen = new ShellOpen { Elevated = true } });
        recorder.RecordIncoming("Sam", new SessionPayload { KeyEvent = new KeyEvent() }); // input is never recorded
        await recorder.DisposeAsync();

        var entries = Open();

        Assert.NotNull(_sent[0].RecordingData.Header);
        Assert.All(_sent.Skip(1), f => Assert.Null(f.RecordingData.Header));
        Assert.Equal(Enumerable.Range(1, _sent.Count).Select(i => (ulong)i), _sent.Select(f => f.RecordingData.Sequence));
        Assert.Equal(7, entries.Count);
        Assert.Equal(("viewer_joined", "Sam"), (entries[0].Event.Kind, entries[0].Event.Detail));
        Assert.Equal(("Sam", true, "Hello"), (entries[1].Chat.Author, entries[1].Chat.FromSupporter, entries[1].Chat.Text));
        Assert.Equal(("Customer", false, "Hi"), (entries[2].Chat.Author, entries[2].Chat.FromSupporter, entries[2].Chat.Text));
        Assert.Equal(("setup.exe", 42UL, true, "Sam"), (entries[3].File.Name, entries[3].File.Size, entries[3].File.ToCustomer, entries[3].File.Supporter));
        Assert.Equal(("log.txt", false), (entries[4].File.Name, entries[4].File.ToCustomer));
        Assert.Equal(("admin_shell_opened", "Sam"), (entries[5].Event.Kind, entries[5].Event.Detail));
        Assert.Equal("ended", entries[6].Event.Kind);
    }

    [Fact]
    public async Task Stills_AreRecordedWhenChanged_OrAfterTheRefresh()
    {
        var screen = new FakeScreenSource();
        var streamer = new ScreenStreamer(screen);
        var recorder = Create(streamer.CaptureStill);

        recorder.CaptureStill(CancellationToken.None);                 // first: recorded
        _clock.Advance(TimeSpan.FromSeconds(1));
        recorder.CaptureStill(CancellationToken.None);                 // unchanged: skipped
        screen.Content = 2;
        recorder.CaptureStill(CancellationToken.None);                 // changed: recorded
        _clock.Advance(SessionRecorder.StillRefresh);
        recorder.CaptureStill(CancellationToken.None);                 // unchanged, but due for a refresh
        screen.Unavailable = true;
        recorder.CaptureStill(CancellationToken.None);                 // nothing to record
        await recorder.DisposeAsync();
        await streamer.DisposeAsync();

        var stills = Open().Where(e => e.BodyCase == RecordingEntry.BodyOneofCase.Screen).ToList();
        Assert.Equal(3, stills.Count);
        Assert.Equal((1920U, 1080U), (stills[0].Screen.Width, stills[0].Screen.Height)); // the primary monitor
        Assert.Equal([1, 1, 50], stills[0].Screen.Jpeg.ToByteArray()); // recording quality
        Assert.Equal(2, stills[1].Screen.Jpeg[0]);
        Assert.Equal(1000UL, stills[1].OffsetMs);
    }

    [Fact]
    public async Task Stills_OfABusyLargeScreen_UseALowerQuality_OrAreSkipped()
    {
        var screen = new FakeScreenSource { ImageSizeForQuality = q => q * 20_000 }; // quality 50: about 1 MB
        var streamer = new ScreenStreamer(screen);

        Assert.Equal(25, Quality(streamer)); // halved once: 500 KB
        Assert.Equal(25, Quality(streamer)); // stays lower while the stills are large

        screen.ImageSizeForQuality = _ => 100;
        Assert.Equal(25, Quality(streamer)); // small again: raised step by step for the next ones
        Assert.Equal(35, Quality(streamer));

        screen.ImageSizeForQuality = _ => ScreenStreamer.MaxStillSize + 1;
        Assert.Null(streamer.CaptureStill(CancellationToken.None)); // even the lowest quality is too large: skipped
        screen.ImageSizeForQuality = _ => 100;
        Assert.Equal(10, Quality(streamer)); // starts again at the lowest quality, then raises it
        Assert.Equal(20, Quality(streamer));
        await streamer.DisposeAsync();
    }

    [Fact]
    public async Task AnEntryAboveTheMessageLimit_IsDropped_AndTheHeaderGoesWithTheNext()
    {
        var recorder = Create();
        recorder.Record(new RecordingEntry { Screen = new RecordedScreen { Jpeg = ByteString.CopyFrom(new byte[FrameCodec.MaxPayloadSize]) } });
        recorder.RecordEvent("next");
        await recorder.DisposeAsync();

        Assert.NotNull(_sent[0].RecordingData.Header);
        Assert.Equal(1UL, _sent[0].RecordingData.Sequence);
        Assert.Equal(["next", "ended"], Open().Select(e => e.Event.Kind));
    }

    [Fact]
    public async Task SendFailures_LoseOnlyThatChunk()
    {
        var calls = 0;
        var recorder = new SessionRecorder(SessionId, Key(), (frame, _) =>
        {
            if (++calls == 2)
            {
                throw new IOException("connection lost");
            }

            lock (_sent)
            {
                _sent.Add(frame);
            }

            return Task.CompletedTask;
        }, null, _clock);

        recorder.RecordEvent("a");
        recorder.RecordEvent("b");
        recorder.RecordEvent("c");
        await recorder.DisposeAsync();

        Assert.Equal([1UL, 3UL, 4UL], _sent.Select(f => f.RecordingData.Sequence));
        Assert.Equal(["a", "c", "ended"], Open().Select(e => e.Event.Kind));
    }

    [Fact]
    public async Task AFailedCapture_DoesNotEndTheStills()
    {
        var captures = 0;
        var recorded = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var recorder = new SessionRecorder(SessionId, Key(), (frame, _) =>
        {
            lock (_sent)
            {
                _sent.Add(frame);
            }

            recorded.TrySetResult();
            return Task.CompletedTask;
        }, Capture, TimeProvider.System);

        EncodedFrame? Capture(CancellationToken cancellationToken) => ++captures == 1
            ? throw new InvalidOperationException("display mode changed")
            : new EncodedFrame(VideoCodec.Jpeg, 64, 48, new byte[10], Keyframe: true);

        recorder.StartStills();
        await recorded.Task.WaitAsync(TimeSpan.FromSeconds(10));
        await recorder.DisposeAsync();

        Assert.True(captures >= 2);
        Assert.Contains(Open(), e => e.BodyCase == RecordingEntry.BodyOneofCase.Screen);
    }

    [Fact]
    public async Task TheHeaderChunk_IsRetriedUntilItGetsOut()
    {
        var attempts = 0;
        var recorder = new SessionRecorder(SessionId, Key(), (frame, _) =>
        {
            if (frame.RecordingData.Header is not null && ++attempts < 3)
            {
                throw new IOException("not connected yet");
            }

            lock (_sent)
            {
                _sent.Add(frame);
            }

            return Task.CompletedTask;
        }, null, TimeProvider.System);

        recorder.RecordEvent("first");
        for (var i = 0; i < 100 && _sent.Count == 0; i++)
        {
            await Task.Delay(50);
        }

        await recorder.DisposeAsync();

        Assert.Equal(3, attempts);
        Assert.NotNull(_sent[0].RecordingData.Header);
        Assert.Equal(["first", "ended"], Open().Select(e => e.Event.Kind));
    }

    /// <summary>The JPEG quality of the next still (the fake screen writes it into the last byte).</summary>
    private static int? Quality(ScreenStreamer streamer) => streamer.CaptureStill(CancellationToken.None)?.Data[^1];

    private SessionRecorder Create(Func<CancellationToken, EncodedFrame?>? stills = null) =>
        new(SessionId, Key(), (frame, _) =>
        {
            lock (_sent)
            {
                _sent.Add(frame);
            }

            return Task.CompletedTask;
        }, stills, _clock);

    private RecordingKey Key() => new() { KeyId = new string('a', 32), PublicKey = ByteString.CopyFrom(_server.ExportSubjectPublicKeyInfo()) };

    private List<RecordingEntry> Open()
    {
        using var opener = RecordingCrypto.Open(SessionId, _sent[0].RecordingData.Header, _server);
        return _sent.Select(f => RecordingEntry.Parser.ParseFrom(opener.Open(f.RecordingData.Sequence, f.RecordingData.Ciphertext.Span)!)).ToList();
    }

    /// <summary>A clock that only moves when told (timestamps; timers are not used by these tests).</summary>
    private sealed class ManualClock : TimeProvider
    {
        private long _ticks = 1_000_000;

        public override long TimestampFrequency => TimeSpan.TicksPerSecond;

        public override long GetTimestamp() => Interlocked.Read(ref _ticks);

        public void Advance(TimeSpan by) => Interlocked.Add(ref _ticks, by.Ticks);
    }
}
