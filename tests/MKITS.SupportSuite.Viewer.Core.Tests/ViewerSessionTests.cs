// SPDX-License-Identifier: AGPL-3.0-only
// Copyright (C) MK-ITSolutions and contributors

using System.Net.WebSockets;
using MKITS.SupportSuite.Common.Protocol;
using MKITS.SupportSuite.Common.Protocol.V0;
using MKITS.SupportSuite.Common.Transport;
using MKITS.SupportSuite.Common.Viewer;
using MKITS.SupportSuite.Viewer.Core.Sessions;

namespace MKITS.SupportSuite.Viewer.Core.Tests;

/// <summary>Local behaviour of <see cref="ViewerSession"/>; the protocol runs end to end in the server tests.</summary>
public sealed class ViewerSessionTests
{
    private static readonly ViewerLaunchLink Link =
        ViewerLaunchLink.Create(new Uri("https://support.example.test"), Guid.Parse("0192f0c4-1c2d-7a3b-8000-000000000001"), "ticket");

    [Fact]
    public async Task UnreachableServer_ReportsConnectionFailed()
    {
        await using var session = new ViewerSession(Link, new FailingConnector(), new NoEvents(), "linux");

        var result = await session.RunAsync(CancellationToken.None);

        Assert.Equal(ViewerErrors.ConnectionFailed, result.ErrorCode);
        Assert.False(session.IsReady);
    }

    [Fact]
    public async Task ConnectionThatDropsBeforeTheAnswer_IsALostConnection_NotAVersionProblem()
    {
        // "Open again" is offered for lost connections; "download the viewer again" would have sent the supporter the wrong way.
        await using var session = new ViewerSession(Link, new DroppingConnector(), new NoEvents(), "linux");

        var result = await session.RunAsync(CancellationToken.None);

        Assert.Equal(ViewerErrors.ConnectionLost, result.ErrorCode);
    }

    [Fact]
    public async Task ConnectionThatDropsAfterTheHello_IsALostConnection_NotAnInvalidLink()
    {
        var connector = new ScriptedConnector(writesFail: false, new Frame { HelloAck = new HelloAck() });
        await using var session = new ViewerSession(Link, connector, new NoEvents(), "linux");

        var result = await session.RunAsync(CancellationToken.None);

        Assert.Equal(ViewerErrors.ConnectionLost, result.ErrorCode);
    }

    [Fact]
    public async Task ConnectionThatBreaksWhileSending_IsALostConnection_AndDoesNotThrow()
    {
        await using var session = new ViewerSession(Link, new ScriptedConnector(writesFail: true), new NoEvents(), "linux");

        var result = await session.RunAsync(CancellationToken.None);

        Assert.Equal(ViewerErrors.ConnectionLost, result.ErrorCode);
    }

    [Fact]
    public async Task ConnectionThatBreaksWhileAnsweringAPing_IsALostConnection_AndDoesNotThrow()
    {
        var connector = new ScriptedConnector(
            3,
            new Frame { HelloAck = new HelloAck() },
            new Frame { AuthResult = new AuthResult { Ok = true, PeerId = "viewer" } },
            new Frame { Ping = new Ping { TimestampMs = 1 } });
        await using var session = new ViewerSession(Link, connector, new NoEvents(), "linux");

        var result = await session.RunAsync(CancellationToken.None);

        Assert.Equal(ViewerErrors.ConnectionLost, result.ErrorCode);
    }

    [Fact]
    public async Task SendBeforeTheKeyExchange_IsDropped()
    {
        await using var session = new ViewerSession(Link, new FailingConnector(), new NoEvents(), "linux");

        Assert.False(await session.SendAsync(new SessionPayload { ChatMessage = new ChatMessage { Text = "x" } }, CancellationToken.None));
        await Assert.ThrowsAsync<ArgumentException>(() => session.SendAsync(new SessionPayload(), CancellationToken.None));
    }

    [Fact]
    public async Task DisposeTwice_IsHarmless()
    {
        var session = new ViewerSession(Link, new FailingConnector(), new NoEvents(), "linux");
        await session.RunAsync(CancellationToken.None);

        await session.DisposeAsync();
        await session.DisposeAsync();
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)] // the handshake hangs: the server would refuse an EndSession in the middle of it
    public async Task EndAsync_WithoutAConfirmation_ReportsTheConnectionLost(bool authenticated)
    {
        // A dead connection nobody has noticed yet: "End session" did nothing for up to 90 seconds.
        var ack = new Frame { HelloAck = new HelloAck() };
        using var socket = authenticated
            ? new SilentSocket(ack, new Frame { AuthResult = new AuthResult { Ok = true, PeerId = "v1" } })
            : new SilentSocket(ack);
        await using var session = new ViewerSession(Link, new SilentConnector(socket), new NoEvents(), "linux");
        var run = session.RunAsync(CancellationToken.None);
        await socket.AllDelivered.WaitAsync(TimeSpan.FromSeconds(10));

        await session.EndAsync(CancellationToken.None).WaitAsync(ViewerSession.EndTimeout + TimeSpan.FromSeconds(10));

        var result = await run.WaitAsync(TimeSpan.FromSeconds(10));
        Assert.Equal(ViewerErrors.ConnectionLost, result.ErrorCode);
        Assert.Null(result.EndReason);
        Assert.Equal(authenticated, socket.Sent.Any(f => f.BodyCase == Frame.BodyOneofCase.EndSession));
    }

    private sealed class SilentConnector(WebSocket socket) : IWebSocketConnector
    {
        public Task<WebSocket> ConnectAsync(Uri uri, CancellationToken cancellationToken) => Task.FromResult(socket);
    }

    /// <summary>Delivers its frames, then takes everything and answers nothing.</summary>
    private sealed class SilentSocket(params Frame[] frames) : WebSocket
    {
        private readonly TaskCompletionSource _allDelivered = new(TaskCreationOptions.RunContinuationsAsynchronously);
        private readonly CancellationTokenSource _aborted = new();
        private int _received;

        /// <summary>The viewer handled every frame and waits for the next one.</summary>
        public Task AllDelivered => _allDelivered.Task;

        public System.Collections.Concurrent.ConcurrentQueue<Frame> Sent { get; } = new();

        public override WebSocketCloseStatus? CloseStatus => null;

        public override string? CloseStatusDescription => null;

        public override WebSocketState State => _aborted.IsCancellationRequested ? WebSocketState.Aborted : WebSocketState.Open;

        public override string? SubProtocol => null;

        public override void Abort() => _aborted.Cancel();

        public override Task CloseAsync(WebSocketCloseStatus closeStatus, string? statusDescription, CancellationToken cancellationToken) => Task.CompletedTask;

        public override Task CloseOutputAsync(WebSocketCloseStatus closeStatus, string? statusDescription, CancellationToken cancellationToken) => Task.CompletedTask;

        public override void Dispose()
        {
        }

        public override Task SendAsync(ArraySegment<byte> buffer, WebSocketMessageType messageType, bool endOfMessage, CancellationToken cancellationToken)
        {
            Sent.Enqueue(Frame.Parser.ParseFrom(buffer.AsSpan()));
            return Task.CompletedTask;
        }

        public override async Task<WebSocketReceiveResult> ReceiveAsync(ArraySegment<byte> buffer, CancellationToken cancellationToken)
        {
            if (_received == frames.Length)
            {
                _allDelivered.TrySetResult();
                using var either = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken, _aborted.Token);
                await Task.Delay(Timeout.Infinite, either.Token);
            }

            var bytes = FrameCodec.Encode(frames[_received++]);
            bytes.CopyTo(buffer.AsSpan());
            return new WebSocketReceiveResult(bytes.Length, WebSocketMessageType.Binary, endOfMessage: true);
        }
    }

    private sealed class FailingConnector : IWebSocketConnector
    {
        public Task<WebSocket> ConnectAsync(Uri uri, CancellationToken cancellationToken) =>
            Task.FromException<WebSocket>(new WebSocketException("unreachable"));
    }

    /// <summary>Connects, but the stream ends before any answer.</summary>
    private sealed class DroppingConnector : IWebSocketConnector
    {
        public Task<WebSocket> ConnectAsync(Uri uri, CancellationToken cancellationToken) =>
            Task.FromResult(WebSocket.CreateFromStream(new MemoryStream(), new WebSocketCreationOptions()));
    }

    private sealed class ScriptedConnector(int writesFailAfter, params Frame[] frames) : IWebSocketConnector
    {
        public ScriptedConnector(bool writesFail, params Frame[] frames)
            : this(writesFail ? 0 : int.MaxValue, frames)
        {
        }

        public Task<WebSocket> ConnectAsync(Uri uri, CancellationToken cancellationToken) => ScriptedStream.ClientAsync(writesFailAfter, frames);
    }

    private sealed class NoEvents : IViewerSessionEvents
    {
        public void OnStatusChanged(SessionStatus status, string? endReason)
        {
        }

        public void OnReady(string securityCode)
        {
        }

        public void OnPayload(SessionPayload payload)
        {
        }

        public void OnReconnecting()
        {
        }

        public void OnParticipantsChanged(ParticipantsView participants)
        {
        }

        public void OnError(string code)
        {
        }
    }
}
