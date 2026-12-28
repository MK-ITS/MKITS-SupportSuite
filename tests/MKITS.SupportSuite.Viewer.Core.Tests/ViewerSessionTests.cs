// SPDX-License-Identifier: AGPL-3.0-only
// Copyright (C) MK-ITSolutions and contributors

using System.Net.WebSockets;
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

        public void OnError(string code)
        {
        }
    }
}
