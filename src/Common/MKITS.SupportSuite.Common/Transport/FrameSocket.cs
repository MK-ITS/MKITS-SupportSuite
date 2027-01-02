// SPDX-License-Identifier: AGPL-3.0-only
// Copyright (C) MK-ITSolutions and contributors

using System.Buffers;
using System.Net.WebSockets;
using MKITS.SupportSuite.Common.Protocol;
using MKITS.SupportSuite.Common.Protocol.V0;

namespace MKITS.SupportSuite.Common.Transport;

/// <summary>
/// Sends and receives protocol frames over one WebSocket. Sending is serialized (WebSocket allows one
/// concurrent send) and never cut off (<see cref="SendGate"/>); receiving must happen on a single loop. With an
/// <c>idleTimeout</c>, a connection that delivers nothing for that long counts as lost: a dropped NAT mapping, a Wi-Fi
/// switch or a sleeping router often leave a TCP connection that is dead without any error, for many minutes.
/// <see cref="Watch"/> notices it sooner.
/// </summary>
public sealed class FrameSocket(WebSocket socket, TimeSpan? idleTimeout = null, TimeProvider? timeProvider = null) : IAsyncDisposable
{
    /// <summary>
    /// For clients: the server sends a <c>Ping</c> every 30 s (docs/protocol.md §1), so three missed pings mean the
    /// connection is gone – the client then reconnects instead of waiting for TCP to notice.
    /// </summary>
    public static readonly TimeSpan ClientIdleTimeout = TimeSpan.FromSeconds(90);

    /// <summary>While watched: after this long without a byte the server is asked whether it is still there.</summary>
    internal static readonly TimeSpan AskAfter = TimeSpan.FromSeconds(15);

    /// <summary>Without a byte for this long after the question, the connection counts as lost.</summary>
    internal static readonly TimeSpan AnswerTimeout = TimeSpan.FromSeconds(15);

    private static readonly TimeSpan CheckInterval = TimeSpan.FromSeconds(5);

    private readonly TimeProvider _timeProvider = timeProvider ?? TimeProvider.System;
    private readonly SendGate _sends = new();
    private readonly Lock _watchGate = new();
    private ITimer? _timer;
    private bool _watched;
    private bool _disposed;

    /// <summary>Since when a receive waits for the next byte; <c>null</c> while the last frame is being handled.</summary>
    private long? _silentSince;

    /// <summary>When the server was asked; <c>null</c> once anything arrived.</summary>
    private long? _askedAt;

    public bool IsOpen => socket.State == WebSocketState.Open;

    public async Task SendAsync(Frame frame, CancellationToken cancellationToken)
    {
        var bytes = FrameCodec.Encode(frame);
        await _sends.RunAsync(() => SendCompletelyAsync(bytes), cancellationToken).ConfigureAwait(false);
    }

    /// <summary>
    /// For connections somebody is looking at: a silent one is asked (<c>Ping</c>) after 15 seconds and dropped 15 seconds
    /// later, instead of showing a picture that no longer moves until the idle timeout. Only after the handshake – before
    /// it, the server takes nothing else. Idle devices are not watched: that would double their traffic.
    /// </summary>
    public void Watch(bool on)
    {
        lock (_watchGate)
        {
            _watched = on;
            UpdateTimer();
        }
    }

    /// <summary>Asks now, e.g. after a change of the network: the connection is usually dead then, but nothing says so.</summary>
    public void CheckNow()
    {
        lock (_watchGate)
        {
            if (_disposed || _askedAt is not null)
            {
                return;
            }

            Ask();
            UpdateTimer();
        }
    }

    private void UpdateTimer()
    {
        var needed = !_disposed && (_watched || _askedAt is not null);
        if (needed)
        {
            _timer ??= _timeProvider.CreateTimer(_ => Check(), null, CheckInterval, CheckInterval);
        }
        else
        {
            _timer?.Dispose();
            _timer = null;
        }
    }

    private void Check()
    {
        lock (_watchGate)
        {
            if (_askedAt is { } asked)
            {
                // Not while a frame is handled: the answer may be waiting behind it.
                if (_silentSince is { } since && _timeProvider.GetElapsedTime(Math.Max(asked, since)) >= AnswerTimeout)
                {
                    socket.Abort();
                }
            }
            else if (_watched && _silentSince is { } since && _timeProvider.GetElapsedTime(since) >= AskAfter)
            {
                Ask();
            }

            UpdateTimer();
        }
    }

    private void Ask()
    {
        _askedAt = _timeProvider.GetTimestamp();
        _ = AskAsync();
    }

    private async Task AskAsync()
    {
        try
        {
            await SendAsync(new Frame { Ping = new Ping { TimestampMs = (ulong)_timeProvider.GetUtcNow().ToUnixTimeMilliseconds() } }, CancellationToken.None).ConfigureAwait(false);
        }
        catch (Exception ex) when (ex is WebSocketException or IOException or ObjectDisposedException or InvalidOperationException)
        {
            // gone: the pending receive reports it
        }
    }

    /// <summary>A receive begins to wait, or something arrived.</summary>
    private void NoteWaiting(bool heard)
    {
        lock (_watchGate)
        {
            _silentSince = _timeProvider.GetTimestamp();
            if (heard)
            {
                _askedAt = null;
            }
        }
    }

    private void NoteHandling()
    {
        lock (_watchGate)
        {
            _silentSince = null;
        }
    }

    /// <summary>Drops the connection at once; a running <see cref="ReceiveAsync"/> then reports it as lost.</summary>
    public void Abort() => socket.Abort();

    /// <summary>
    /// Next frame, or <c>null</c> if the connection closed, delivered something undecodable or stayed silent longer
    /// than the idle timeout.
    /// </summary>
    public async Task<Frame?> ReceiveAsync(CancellationToken cancellationToken)
    {
        var buffer = ArrayPool<byte>.Shared.Rent(FrameCodec.MaxMessageSize);
        using var idle = idleTimeout.HasValue ? CancellationTokenSource.CreateLinkedTokenSource(cancellationToken) : null;
        idle?.CancelAfter(idleTimeout.GetValueOrDefault()); // only set with a timeout
        var receiveToken = idle?.Token ?? cancellationToken;
        NoteWaiting(heard: false);
        try
        {
            var length = 0;
            while (true)
            {
                if (length >= FrameCodec.MaxMessageSize)
                {
                    return null;
                }

                var result = await socket.ReceiveAsync(buffer.AsMemory(length, FrameCodec.MaxMessageSize - length), receiveToken).ConfigureAwait(false);
                if (result.MessageType != WebSocketMessageType.Binary)
                {
                    return null;
                }

                length += result.Count;
                NoteWaiting(heard: true);
                if (result.EndOfMessage)
                {
                    break;
                }

                idle?.CancelAfter(idleTimeout.GetValueOrDefault()); // a large picture on a slow line is not silence
            }

            return FrameCodec.TryDecode(buffer.AsSpan(0, length), out var frame) ? frame : null;
        }
        catch (Exception ex) when (ex is WebSocketException or IOException or ObjectDisposedException)
        {
            return null; // connection lost
        }
        catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested)
        {
            // Silent too long: lost, even if TCP has not noticed yet. Or the connection was aborted, which a pending receive
            // reports as canceled as well – for a caller who canceled nothing, that is a lost connection.
            socket.Abort();
            return null;
        }
        finally
        {
            NoteHandling();
            ArrayPool<byte>.Shared.Return(buffer);
        }
    }

    private async Task SendCompletelyAsync(byte[] bytes)
    {
        try
        {
            await socket.SendAsync(new ArraySegment<byte>(bytes), WebSocketMessageType.Binary, endOfMessage: true, CancellationToken.None).ConfigureAwait(false);
        }
        catch (OperationCanceledException ex)
        {
            // Nobody can cancel this send: the connection was aborted during it, and callers expect that as an error.
            throw new WebSocketException("The connection was aborted.", ex);
        }
    }

    public async ValueTask DisposeAsync()
    {
        lock (_watchGate)
        {
            _disposed = true;
            UpdateTimer();
        }

        if (socket.State is WebSocketState.Open or WebSocketState.CloseReceived)
        {
            try
            {
                using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(2));
                await socket.CloseAsync(WebSocketCloseStatus.NormalClosure, null, timeout.Token).ConfigureAwait(false);
            }
            catch (Exception ex) when (ex is WebSocketException or OperationCanceledException or IOException or ObjectDisposedException)
            {
                // best effort
            }
        }

        socket.Dispose();
        _sends.Dispose();
    }
}
