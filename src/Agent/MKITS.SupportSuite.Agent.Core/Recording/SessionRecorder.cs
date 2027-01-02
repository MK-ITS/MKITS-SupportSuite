// SPDX-License-Identifier: AGPL-3.0-only
// Copyright (C) MK-ITSolutions and contributors

using System.Collections.Concurrent;
using System.Security.Cryptography;
using System.Threading.Channels;
using Google.Protobuf;
using MKITS.SupportSuite.Agent.Core.Features;
using MKITS.SupportSuite.Common.Crypto;
using MKITS.SupportSuite.Common.Protocol;
using MKITS.SupportSuite.Common.Protocol.V0;

namespace MKITS.SupportSuite.Agent.Core.Recording;

/// <summary>
/// Records a session for the server (ADR-0031): entries are sealed to the server's recording key in the order they
/// happen and sent by one background loop as <c>RecordingData</c>. Screen stills come from <c>stills</c> at most
/// twice a second, only when the image changed (and every 10 s). When the connection is busy or gone, entries are
/// dropped rather than blocking the session – the sequence numbers simply have gaps. An entry too large for one relay
/// message is never sealed (the relay would close the agent's connection): it is dropped without using a sequence number.
/// </summary>
internal sealed class SessionRecorder : IAsyncDisposable
{
    /// <summary>Announced in <c>Hello.capabilities</c>: this agent records when the server asks for it.</summary>
    public const string Capability = "recording.v0";

    internal static readonly TimeSpan StillInterval = TimeSpan.FromMilliseconds(500);
    internal static readonly TimeSpan StillRefresh = TimeSpan.FromSeconds(10);
    private const int QueueCapacity = 64;
    private static readonly TimeSpan HeaderRetryDelay = TimeSpan.FromSeconds(1);

    private readonly string _sessionId;
    private readonly RecordingSealer _sealer;
    private readonly Func<Frame, CancellationToken, Task> _send;
    private readonly Func<CancellationToken, EncodedFrame?>? _stills;
    private readonly TimeProvider _timeProvider;
    private readonly long _started;
    private readonly Lock _sealLock = new();
    private readonly Channel<Frame> _queue = System.Threading.Channels.Channel.CreateBounded<Frame>(
        new BoundedChannelOptions(QueueCapacity) { FullMode = BoundedChannelFullMode.DropWrite, SingleReader = true });

    private readonly CancellationTokenSource _stop = new();
    private readonly Task _sender;
    private Task _stillLoop = Task.CompletedTask;
    private byte[]? _lastStillHash;
    private long _lastStillAt;
    private bool _headerSent;

    /// <summary>Files of the customer that are already recorded.</summary>
    private readonly ConcurrentDictionary<string, byte> _offered = new(StringComparer.Ordinal);

    /// <param name="sessionId">The session's wire id.</param>
    /// <param name="key">The server's recording key from <c>SessionAssigned</c>.</param>
    /// <param name="send">Sends a frame to the server (throws when the connection is gone).</param>
    /// <param name="stills">Captures a JPEG still of the screen, or <c>null</c> to record without images.</param>
    /// <param name="timeProvider">Clock for offsets and the still interval.</param>
    public SessionRecorder(
        string sessionId, RecordingKey key, Func<Frame, CancellationToken, Task> send, Func<CancellationToken, EncodedFrame?>? stills,
        TimeProvider timeProvider)
    {
        _sessionId = sessionId;
        _sealer = RecordingCrypto.Seal(sessionId, key);
        _send = send;
        _stills = stills;
        _timeProvider = timeProvider;
        _started = timeProvider.GetTimestamp();
        _sender = Task.Run(SendLoopAsync);
    }

    /// <summary>Starts capturing screen stills (no-op without a still source or when already running).</summary>
    public void StartStills()
    {
        if (_stills is not null && _stillLoop.IsCompleted && !_stop.IsCancellationRequested)
        {
            _stillLoop = Task.Run(StillLoopAsync);
        }
    }

    /// <summary>Records an entry now; never blocks and never throws for a full queue.</summary>
    public void Record(RecordingEntry entry)
    {
        ArgumentNullException.ThrowIfNull(entry);
        lock (_sealLock)
        {
            if (_stop.IsCancellationRequested)
            {
                return;
            }

            entry.OffsetMs = (ulong)_timeProvider.GetElapsedTime(_started).TotalMilliseconds;
            if (entry.CalculateSize() > FrameCodec.MaxPayloadSize)
            {
                return; // the margin covers the seal, the header and the envelope
            }

            var (sequence, ciphertext) = _sealer.Seal(entry.ToByteArray());
            var data = new RecordingData { SessionId = _sessionId, Sequence = sequence, Ciphertext = ByteString.CopyFrom(ciphertext) };
            if (!_headerSent)
            {
                data.Header = _sealer.Header; // the first chunk carries it; it is never dropped (the queue is empty then)
                _headerSent = true;
            }

            _ = _queue.Writer.TryWrite(new Frame { RecordingData = data });
        }
    }

    /// <summary>Records what a supporter sent: chat, file offers, shells opened (never input or contents).</summary>
    public void RecordIncoming(string supporter, SessionPayload payload)
    {
        ArgumentNullException.ThrowIfNull(payload);
        switch (payload.BodyCase)
        {
            case SessionPayload.BodyOneofCase.ChatMessage:
                Record(new RecordingEntry { Chat = new RecordedChat { Author = supporter, FromSupporter = true, Text = payload.ChatMessage.Text } });
                break;
            case SessionPayload.BodyOneofCase.FileOffer:
                Record(new RecordingEntry
                {
                    File = new RecordedFile { Name = payload.FileOffer.Name, Size = payload.FileOffer.Size, ToCustomer = true, Supporter = supporter },
                });
                break;
            case SessionPayload.BodyOneofCase.ShellOpen:
                RecordEvent(payload.ShellOpen.Elevated ? "admin_shell_opened" : "shell_opened", supporter);
                break;
            default:
                break;
        }
    }

    /// <summary>Records what the customer sent to the supporters: chat and file offers.</summary>
    public void RecordOutgoing(SessionPayload payload)
    {
        ArgumentNullException.ThrowIfNull(payload);
        switch (payload.BodyCase)
        {
            case SessionPayload.BodyOneofCase.ChatMessage when payload.ChatMessage.FromSupporter:
                break; // a supporter's message passed on to the others: recorded when it arrived
            case SessionPayload.BodyOneofCase.ChatMessage:
                Record(new RecordingEntry { Chat = new RecordedChat { Author = payload.ChatMessage.Author, Text = payload.ChatMessage.Text } });
                break;
            // One file is offered to each supporter: one entry.
            case SessionPayload.BodyOneofCase.FileOffer when _offered.TryAdd(payload.FileOffer.TransferId, 0):
                Record(new RecordingEntry { File = new RecordedFile { Name = payload.FileOffer.Name, Size = payload.FileOffer.Size } });
                break;
            default:
                break;
        }
    }

    public void RecordEvent(string kind, string detail = "") =>
        Record(new RecordingEntry { Event = new RecordedEvent { Kind = kind, Detail = detail } });

    /// <summary>Records the end, sends what is queued (briefly) and stops.</summary>
    public async ValueTask DisposeAsync()
    {
        RecordEvent("ended");
        lock (_sealLock)
        {
            _stop.Cancel();
            _queue.Writer.TryComplete();
        }

        await _stillLoop.ConfigureAwait(false);
        await _sender.WaitAsync(TimeSpan.FromSeconds(5), _timeProvider).ConfigureAwait(ConfigureAwaitOptions.SuppressThrowing);
        _sealer.Dispose();
        _stop.Dispose();
    }

    /// <summary>One capture: records it if it differs from the last still or the last one is older than the refresh.</summary>
    internal void CaptureStill(CancellationToken cancellationToken)
    {
        if (_stills?.Invoke(cancellationToken) is not { Codec: VideoCodec.Jpeg } frame || frame.Data.Length == 0)
        {
            return;
        }

        var hash = SHA256.HashData(frame.Data);
        var now = _timeProvider.GetTimestamp();
        if (_lastStillHash is not null && hash.AsSpan().SequenceEqual(_lastStillHash)
            && _timeProvider.GetElapsedTime(_lastStillAt, now) < StillRefresh)
        {
            return;
        }

        (_lastStillHash, _lastStillAt) = (hash, now);
        Record(new RecordingEntry
        {
            Screen = new RecordedScreen { Width = (uint)frame.Width, Height = (uint)frame.Height, Jpeg = ByteString.CopyFrom(frame.Data) },
        });
    }

    private async Task SendLoopAsync()
    {
        await foreach (var frame in _queue.Reader.ReadAllAsync().ConfigureAwait(false))
        {
            // The first chunk carries the header the server needs to accept all others: it is retried until it got
            // out (the agent reconnects) or the recording stops. Any other chunk is simply missing if it fails.
            var essential = frame.RecordingData.Header is not null;
            while (!await TrySendAsync(frame).ConfigureAwait(false) && essential && !_stop.IsCancellationRequested)
            {
                try
                {
                    await Task.Delay(HeaderRetryDelay, _timeProvider, _stop.Token).ConfigureAwait(false);
                }
                catch (OperationCanceledException)
                {
                    break;
                }
            }
        }
    }

    private async Task<bool> TrySendAsync(Frame frame)
    {
        try
        {
            await _send(frame, CancellationToken.None).ConfigureAwait(false);
            return true;
        }
        catch (Exception ex) when (ex is IOException or System.Net.WebSockets.WebSocketException or ObjectDisposedException or InvalidOperationException)
        {
            return false; // connection lost
        }
    }

    private async Task StillLoopAsync()
    {
        using var timer = new PeriodicTimer(StillInterval, _timeProvider);
        try
        {
            do
            {
                try
                {
                    CaptureStill(_stop.Token);
                }
                catch (Exception ex) when (ex is not OperationCanceledException)
                {
                    // A failing capture (display mode change, secure desktop) must not end the images for the rest of the
                    // session; try again next time, as the live stream does.
                }
            }
            while (await timer.WaitForNextTickAsync(_stop.Token).ConfigureAwait(false));
        }
        catch (OperationCanceledException)
        {
            // stopped
        }
    }
}
