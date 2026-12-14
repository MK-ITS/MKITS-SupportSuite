// SPDX-License-Identifier: AGPL-3.0-only
// Copyright (C) MK-ITSolutions and contributors

using System.Diagnostics;
using System.Net;
using System.Net.Sockets;
using System.Net.WebSockets;
using MKITS.SupportSuite.Common.Protocol.V0;
using MKITS.SupportSuite.Common.Transport;

namespace MKITS.SupportSuite.Common.Tests.Transport;

/// <summary>A real WebSocket pair over loopback: the "server" side stays silent like a dead connection.</summary>
public sealed class FrameSocketTests : IAsyncDisposable
{
    private readonly TcpListener _listener = new(IPAddress.Loopback, 0);
    private TcpClient? _client;
    private TcpClient? _accepted;
    private WebSocket? _clientSocket;
    private WebSocket? _serverSocket;

    [Fact]
    public async Task ReceiveAsync_SilentLongerThanTheIdleTimeout_ReportsTheConnectionLost()
    {
        var (client, server) = await ConnectAsync();
        await using var socket = new FrameSocket(client, TimeSpan.FromMilliseconds(300));
        await using var peer = new FrameSocket(server);

        await peer.SendAsync(new Frame { Ping = new Ping { TimestampMs = 1 } }, CancellationToken.None);
        Assert.Equal(Frame.BodyOneofCase.Ping, (await socket.ReceiveAsync(CancellationToken.None))?.BodyCase); // alive

        var started = Stopwatch.StartNew();
        Assert.Null(await socket.ReceiveAsync(CancellationToken.None)); // then nothing: lost
        Assert.InRange(started.Elapsed, TimeSpan.FromMilliseconds(250), TimeSpan.FromSeconds(10));
        Assert.False(socket.IsOpen);
    }

    [Fact]
    public async Task ReceiveAsync_WithoutIdleTimeout_WaitsForTheCaller()
    {
        var (client, _) = await ConnectAsync();
        await using var socket = new FrameSocket(client);
        using var cancel = new CancellationTokenSource(TimeSpan.FromMilliseconds(300));

        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => socket.ReceiveAsync(cancel.Token));
    }

    public async ValueTask DisposeAsync()
    {
        _clientSocket?.Dispose();
        _serverSocket?.Dispose();
        _client?.Dispose();
        _accepted?.Dispose();
        _listener.Stop();
        _listener.Dispose();
        await Task.CompletedTask;
    }

    private async Task<(WebSocket Client, WebSocket Server)> ConnectAsync()
    {
        _listener.Start();
        _client = new TcpClient();
        var connecting = _client.ConnectAsync(IPAddress.Loopback, ((IPEndPoint)_listener.LocalEndpoint).Port);
        _accepted = await _listener.AcceptTcpClientAsync();
        await connecting;
        _clientSocket = WebSocket.CreateFromStream(_client.GetStream(), new WebSocketCreationOptions { IsServer = false });
        _serverSocket = WebSocket.CreateFromStream(_accepted.GetStream(), new WebSocketCreationOptions { IsServer = true });
        return (_clientSocket, _serverSocket);
    }
}
