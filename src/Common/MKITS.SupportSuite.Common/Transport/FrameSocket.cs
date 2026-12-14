// SPDX-License-Identifier: AGPL-3.0-only
// Copyright (C) MK-ITSolutions and contributors

using System.Buffers;
using System.Net.WebSockets;
using MKITS.SupportSuite.Common.Protocol;
using MKITS.SupportSuite.Common.Protocol.V0;

namespace MKITS.SupportSuite.Common.Transport;

/// <summary>
/// Sends and receives protocol frames over one WebSocket. Sending is serialized (WebSocket allows one
/// concurrent send); receiving must happen on a single loop. With an <paramref name="idleTimeout"/>, a connection that
/// delivers no frame for that long counts as lost: a dropped NAT mapping, a Wi-Fi switch or a sleeping router often
/// leave a TCP connection that is dead without any error, for many minutes.
/// </summary>
public sealed class FrameSocket(WebSocket socket, TimeSpan? idleTimeout = null) : IAsyncDisposable
{
    /// <summary>
    /// For clients: the server sends a <c>Ping</c> every 30 s (docs/protocol.md §1), so three missed pings mean the
    /// connection is gone – the client then reconnects instead of waiting for TCP to notice.
    /// </summary>
    public static readonly TimeSpan ClientIdleTimeout = TimeSpan.FromSeconds(90);

    private readonly SemaphoreSlim _sendLock = new(1, 1);

    public bool IsOpen => socket.State == WebSocketState.Open;

    public async Task SendAsync(Frame frame, CancellationToken cancellationToken)
    {
        var bytes = FrameCodec.Encode(frame);
        await _sendLock.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            await socket.SendAsync(bytes, WebSocketMessageType.Binary, endOfMessage: true, cancellationToken).ConfigureAwait(false);
        }
        finally
        {
            _sendLock.Release();
        }
    }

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
                if (result.EndOfMessage)
                {
                    break;
                }
            }

            return FrameCodec.TryDecode(buffer.AsSpan(0, length), out var frame) ? frame : null;
        }
        catch (Exception ex) when (ex is WebSocketException or IOException or ObjectDisposedException)
        {
            return null; // connection lost
        }
        catch (OperationCanceledException) when (idle is not null && idle.IsCancellationRequested && !cancellationToken.IsCancellationRequested)
        {
            socket.Abort(); // silent too long: lost, even if TCP has not noticed yet
            return null;
        }
        finally
        {
            ArrayPool<byte>.Shared.Return(buffer);
        }
    }

    public async ValueTask DisposeAsync()
    {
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
        _sendLock.Dispose();
    }
}
