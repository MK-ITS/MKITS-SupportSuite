// SPDX-License-Identifier: AGPL-3.0-only
// Copyright (C) MK-ITSolutions and contributors

using System.Net.WebSockets;
using MKITS.SupportSuite.Common.Protocol;
using MKITS.SupportSuite.Common.Protocol.V0;

namespace MKITS.SupportSuite.Viewer.Core.Tests;

/// <summary>
/// The client side of a WebSocket connection that delivers the given server frames and then ends; what the client
/// sends is discarded – or fails, like a connection that broke while sending.
/// </summary>
internal sealed class ScriptedStream(byte[] incoming, bool writesFail = false) : Stream
{
    private readonly MemoryStream _incoming = new(incoming);

    /// <summary>A client WebSocket that receives <paramref name="frames"/> and then sees the connection end.</summary>
    public static async Task<WebSocket> ClientAsync(bool writesFail, params Frame[] frames)
    {
        using var buffer = new MemoryStream();
        using (var server = WebSocket.CreateFromStream(buffer, new WebSocketCreationOptions { IsServer = true }))
        {
            foreach (var frame in frames)
            {
                await server.SendAsync(FrameCodec.Encode(frame), WebSocketMessageType.Binary, endOfMessage: true, CancellationToken.None);
            }
        }

        return WebSocket.CreateFromStream(new ScriptedStream(buffer.ToArray(), writesFail), new WebSocketCreationOptions());
    }

    public override bool CanRead => true;

    public override bool CanSeek => false;

    public override bool CanWrite => true;

    public override long Length => throw new NotSupportedException();

    public override long Position { get => throw new NotSupportedException(); set => throw new NotSupportedException(); }

    public override int Read(byte[] buffer, int offset, int count) => _incoming.Read(buffer, offset, count);

    public override ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken cancellationToken = default) =>
        _incoming.ReadAsync(buffer, cancellationToken);

    public override void Write(byte[] buffer, int offset, int count)
    {
        if (writesFail)
        {
            throw new IOException("connection reset");
        }
    }

    public override ValueTask WriteAsync(ReadOnlyMemory<byte> buffer, CancellationToken cancellationToken = default) =>
        writesFail ? ValueTask.FromException(new IOException("connection reset")) : ValueTask.CompletedTask;

    public override void Flush()
    {
    }

    public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();

    public override void SetLength(long value) => throw new NotSupportedException();

    protected override void Dispose(bool disposing)
    {
        if (disposing)
        {
            _incoming.Dispose();
        }

        base.Dispose(disposing);
    }
}
