// SPDX-License-Identifier: AGPL-3.0-only
// Copyright (C) MK-ITSolutions and contributors

using System.Diagnostics;
using System.Net;
using System.Net.Sockets;
using System.Net.WebSockets;
using Google.Protobuf;
using MKITS.SupportSuite.Common.Protocol;
using MKITS.SupportSuite.Common.Protocol.V0;
using MKITS.SupportSuite.Common.Transport;

namespace MKITS.SupportSuite.Common.Tests.Transport;

/// <summary>A real WebSocket pair over loopback: the "server" side stays silent like a dead connection.</summary>
public sealed class FrameSocketTests : IAsyncDisposable
{
    private static readonly TimeSpan Limit = TimeSpan.FromSeconds(30);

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
    public async Task Watch_SilentConnection_IsAskedOnce_ThenDropped()
    {
        var (client, server) = await ConnectAsync();
        var time = new Clock();
        await using var socket = new FrameSocket(client, timeProvider: time);
        await using var peer = new FrameSocket(server);
        socket.Watch(true);
        var receiving = socket.ReceiveAsync(CancellationToken.None);

        time.Advance(FrameSocket.AskAfter - TimeSpan.FromSeconds(1));
        time.Advance(TimeSpan.FromSeconds(1));
        var asked = await peer.ReceiveAsync(CancellationToken.None).WaitAsync(Limit);
        Assert.Equal(Frame.BodyOneofCase.Ping, asked?.BodyCase);
        Assert.False(receiving.IsCompleted);

        time.Advance(FrameSocket.AnswerTimeout);
        Assert.Null(await receiving.WaitAsync(Limit));
        Assert.False(socket.IsOpen);
    }

    [Fact]
    public async Task Watch_AnyFrameIsAnAnswer()
    {
        var (client, server) = await ConnectAsync();
        var time = new Clock();
        await using var socket = new FrameSocket(client, timeProvider: time);
        await using var peer = new FrameSocket(server);
        socket.Watch(true);

        for (var i = 0; i < 3; i++)
        {
            var receiving = socket.ReceiveAsync(CancellationToken.None);
            time.Advance(FrameSocket.AskAfter);
            Assert.NotNull(await peer.ReceiveAsync(CancellationToken.None).WaitAsync(Limit));
            await peer.SendAsync(new Frame { Pong = new Pong() }, CancellationToken.None);
            Assert.Equal(Frame.BodyOneofCase.Pong, (await receiving.WaitAsync(Limit))?.BodyCase);

            time.Advance(FrameSocket.AskAfter + FrameSocket.AnswerTimeout); // the frame is being handled: that is not silence
        }

        Assert.True(socket.IsOpen);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task CheckNow_DropsAConnectionThatDoesNotAnswer(bool answers)
    {
        var (client, server) = await ConnectAsync();
        var time = new Clock();
        await using var socket = new FrameSocket(client, timeProvider: time); // an idle device: not watched
        await using var peer = new FrameSocket(server);
        var receiving = socket.ReceiveAsync(CancellationToken.None);

        socket.CheckNow();
        socket.CheckNow(); // network changes come in bursts
        Assert.NotNull(await peer.ReceiveAsync(CancellationToken.None).WaitAsync(Limit));
        if (answers)
        {
            await peer.SendAsync(new Frame { Pong = new Pong() }, CancellationToken.None);
            Assert.NotNull(await receiving.WaitAsync(Limit));
            receiving = socket.ReceiveAsync(CancellationToken.None);
        }

        time.Advance(FrameSocket.AnswerTimeout);
        time.Advance(FrameSocket.AnswerTimeout);

        Assert.Equal(answers, socket.IsOpen);
        socket.Abort();
        Assert.Null(await receiving.WaitAsync(Limit));
    }

    [Fact]
    public async Task ReceiveAsync_WithoutIdleTimeout_WaitsForTheCaller()
    {
        var (client, _) = await ConnectAsync();
        await using var socket = new FrameSocket(client);
        using var cancel = new CancellationTokenSource(TimeSpan.FromMilliseconds(300));

        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => socket.ReceiveAsync(cancel.Token));
    }

    [Fact]
    public async Task ReceiveAsync_AbortedMeanwhile_ReportsTheConnectionLost()
    {
        // .NET reports an aborted receive as canceled. That left the agent's connection loop as an exception, although
        // nobody had canceled anything – and with it the installed Windows agent stayed offline until it was restarted.
        var (client, _) = await ConnectAsync();
        await using var socket = new FrameSocket(client);
        using var stopping = new CancellationTokenSource();

        var receiving = socket.ReceiveAsync(stopping.Token);
        socket.Abort();

        Assert.Null(await receiving.WaitAsync(TimeSpan.FromSeconds(10)));
    }

    [Fact]
    public async Task SendAsync_CanceledWhileSending_KeepsTheConnectionForTheOthers()
    {
        var (client, server) = await ConnectAsync();
        await using var socket = new FrameSocket(client);
        await using var peer = new FrameSocket(server);
        var big = new Frame { SessionData = new SessionData { Ciphertext = ByteString.CopyFrom(new byte[FrameCodec.MaxPayloadSize]) } };

        // Until the network buffers are full (the peer does not read): one terminal's output, one file.
        using var closed = new CancellationTokenSource();
        var sent = 0;
        Task sending;
        while (true)
        {
            sending = socket.SendAsync(big, closed.Token);
            if (await Task.WhenAny(sending, Task.Delay(TimeSpan.FromSeconds(2))) != sending)
            {
                break;
            }

            await sending;
            sent++;
        }

        await closed.CancelAsync(); // the supporter closes the terminal or cancels the file
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => sending.WaitAsync(TimeSpan.FromSeconds(10)));

        var next = socket.SendAsync(new Frame { Ping = new Ping { TimestampMs = 7 } }, CancellationToken.None);
        for (var i = 0; i <= sent; i++)
        {
            Assert.Equal(Frame.BodyOneofCase.SessionData, (await ReceiveAsync())?.BodyCase); // the canceled one arrives, too
        }

        Assert.Equal(7ul, (await ReceiveAsync())?.Ping.TimestampMs);
        await next;
        Assert.True(socket.IsOpen);

        Task<Frame?> ReceiveAsync() => peer.ReceiveAsync(CancellationToken.None).WaitAsync(TimeSpan.FromSeconds(10));
    }

    [Fact]
    public async Task SendAsync_AbortedWhileSending_IsAConnectionError()
    {
        var (client, _) = await ConnectAsync();
        await using var socket = new FrameSocket(client);
        socket.Abort();

        await Assert.ThrowsAsync<WebSocketException>(() => socket.SendAsync(new Frame { Ping = new Ping() }, CancellationToken.None));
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

    /// <summary>Moves only on request, and its timers with it.</summary>
    private sealed class Clock : TimeProvider
    {
        private readonly List<Timer> _timers = [];
        private TimeSpan _now;

        public override long TimestampFrequency => TimeSpan.TicksPerSecond;

        public override long GetTimestamp() => _now.Ticks;

        public override ITimer CreateTimer(TimerCallback callback, object? state, TimeSpan dueTime, TimeSpan period)
        {
            var timer = new Timer(() => callback(state), _timers);
            _timers.Add(timer);
            return timer;
        }

        public void Advance(TimeSpan delta)
        {
            _now += delta;
            foreach (var timer in _timers.ToList())
            {
                timer.Fire();
            }
        }

        private sealed class Timer(Action fire, List<Timer> timers) : ITimer
        {
            public void Fire() => fire();

            public bool Change(TimeSpan dueTime, TimeSpan period) => true;

            public void Dispose() => timers.Remove(this);

            public ValueTask DisposeAsync()
            {
                Dispose();
                return ValueTask.CompletedTask;
            }
        }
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
