// SPDX-License-Identifier: AGPL-3.0-only
// Copyright (C) MK-ITSolutions and contributors

using System.Net.WebSockets;
using MKITS.SupportSuite.Common.Protocol;
using MKITS.SupportSuite.Common.Protocol.V0;

namespace MKITS.SupportSuite.Viewer.Core.Tests;

/// <summary>
/// The client side of a WebSocket connection that delivers the given server frames one at a time and then ends; what
/// the client sends is discarded – or fails, like a connection that broke while sending (from the start, or once a
/// number of server frames has been delivered).
/// </summary>
internal sealed class ScriptedStream : Stream
{
    private readonly byte[] _incoming;
    private readonly int[] _ends;
    private readonly int _writesFailAfter;
    private int _position;

    private ScriptedStream(byte[] incoming, int[] ends, int writesFailAfter)
    {
        _incoming = incoming;
        _ends = ends;
        _writesFailAfter = writesFailAfter;
    }

    /// <summary>A client WebSocket that receives <paramref name="frames"/> and then sees the connection end.</summary>
    public static Task<WebSocket> ClientAsync(bool writesFail, params Frame[] frames) => ClientAsync(writesFail ? 0 : int.MaxValue, frames);

    /// <summary>As above; sending fails once <paramref name="writesFailAfter"/> server frames were delivered.</summary>
    public static async Task<WebSocket> ClientAsync(int writesFailAfter, params Frame[] frames)
    {
        using var buffer = new MemoryStream();
        var ends = new List<int>();
        using (var server = WebSocket.CreateFromStream(buffer, new WebSocketCreationOptions { IsServer = true }))
        {
            foreach (var frame in frames)
            {
                await server.SendAsync(FrameCodec.Encode(frame), WebSocketMessageType.Binary, endOfMessage: true, CancellationToken.None);
                ends.Add((int)buffer.Length);
            }
        }

        return WebSocket.CreateFromStream(new ScriptedStream(buffer.ToArray(), [.. ends], writesFailAfter), new WebSocketCreationOptions());
    }

    public override bool CanRead => true;

    public override bool CanSeek => false;

    public override bool CanWrite => true;

    public override long Length => throw new NotSupportedException();

    public override long Position { get => throw new NotSupportedException(); set => throw new NotSupportedException(); }

    private int Delivered => _ends.Count(end => end <= _position);

    public override int Read(byte[] buffer, int offset, int count) => Read(buffer.AsSpan(offset, count));

    public override int Read(Span<byte> buffer)
    {
        // One server frame at a time, so the client has not read ahead when a write is meant to fail.
        var next = _ends.FirstOrDefault(end => end > _position, _incoming.Length);
        var count = Math.Min(buffer.Length, next - _position);
        _incoming.AsSpan(_position, count).CopyTo(buffer);
        _position += count;
        return count;
    }

    public override ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken cancellationToken = default) =>
        ValueTask.FromResult(Read(buffer.Span));

    public override void Write(byte[] buffer, int offset, int count)
    {
        if (Delivered >= _writesFailAfter)
        {
            throw new IOException("connection reset");
        }
    }

    public override ValueTask WriteAsync(ReadOnlyMemory<byte> buffer, CancellationToken cancellationToken = default) =>
        Delivered >= _writesFailAfter ? ValueTask.FromException(new IOException("connection reset")) : ValueTask.CompletedTask;

    public override void Flush()
    {
    }

    public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();

    public override void SetLength(long value) => throw new NotSupportedException();
}
