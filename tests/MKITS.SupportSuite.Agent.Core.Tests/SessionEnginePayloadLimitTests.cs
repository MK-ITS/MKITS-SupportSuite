// SPDX-License-Identifier: AGPL-3.0-only
// Copyright (C) MK-ITSolutions and contributors

using System.Net;
using System.Net.Sockets;
using System.Net.WebSockets;
using Google.Protobuf;
using MKITS.SupportSuite.Agent.Core.Sessions;
using MKITS.SupportSuite.Common.Crypto;
using MKITS.SupportSuite.Common.Protocol;
using MKITS.SupportSuite.Common.Protocol.V0;
using MKITS.SupportSuite.Common.Transport;

namespace MKITS.SupportSuite.Agent.Core.Tests;

/// <summary>
/// A payload too large for one relay message is dropped by the agent: the relay would otherwise close the agent's
/// connection and interrupt the session for every viewer. A real WebSocket pair over loopback plays the server.
/// </summary>
public sealed class SessionEnginePayloadLimitTests
{
    private const string SessionId = "11111111-2222-3333-4444-555555555555";
    private static readonly TimeSpan Timeout = TimeSpan.FromSeconds(10);

    [Fact]
    public async Task SendAsync_PayloadAboveTheMessageLimit_IsDropped_AndTheSessionGoesOn()
    {
        using var listener = new TcpListener(IPAddress.Loopback, 0);
        listener.Start();
        using var client = new TcpClient();
        var connecting = client.ConnectAsync(IPAddress.Loopback, ((IPEndPoint)listener.LocalEndpoint).Port);
        using var accepted = await listener.AcceptTcpClientAsync();
        await connecting;
        using var agentWebSocket = WebSocket.CreateFromStream(client.GetStream(), new WebSocketCreationOptions { IsServer = false });
        using var serverWebSocket = WebSocket.CreateFromStream(accepted.GetStream(), new WebSocketCreationOptions { IsServer = true });
        await using var agentSocket = new FrameSocket(agentWebSocket);
        await using var server = new FrameSocket(serverWebSocket);
        using var timeout = new CancellationTokenSource(Timeout);

        using var engine = new SessionEngine(new NoQuestionsUi(), [], "support.example.test");
        engine.Attach(agentSocket);
        await engine.HandleAsync(new Frame { SessionAssigned = new SessionAssigned { SessionId = SessionId, OperatorName = "Sam" } }, timeout.Token);
        await engine.HandleAsync(new Frame { ViewerJoined = new ViewerJoined { SessionId = SessionId, ViewerId = "v1", DisplayName = "Sam", Permissions = { "view" } } }, timeout.Token);
        using var viewerKey = new E2EKeyPair();
        await engine.HandleAsync(new Frame { KeyExchange = new KeyExchange { SessionId = SessionId, ViewerId = "v1", EphemeralPublicKey = ByteString.CopyFrom(viewerKey.PublicKey) } }, timeout.Token);
        Assert.Equal(Frame.BodyOneofCase.KeyExchange, (await server.ReceiveAsync(timeout.Token))?.BodyCase);

        await engine.SendAsync("v1", new SessionPayload { ChatMessage = new ChatMessage { Text = new string('x', FrameCodec.MaxPayloadSize) } }, timeout.Token);
        await engine.SendAsync("v1", new SessionPayload { ChatMessage = new ChatMessage { Text = "small" } }, timeout.Token);

        var next = await server.ReceiveAsync(timeout.Token);
        Assert.Equal(Frame.BodyOneofCase.SessionData, next?.BodyCase);
        Assert.True(next!.SessionData.Ciphertext.Length < 1024);
    }

    [Fact]
    public async Task HandleAsync_AFunctionThatFails_DoesNotStopTheOthersOrTheSession()
    {
        using var timeout = new CancellationTokenSource(Timeout);
        var lines = new System.Collections.Concurrent.ConcurrentQueue<string>();
        using var logs = new MKITS.SupportSuite.Agent.Core.Logging.LineLoggerProvider(lines.Enqueue, Microsoft.Extensions.Logging.LogLevel.Information, timestamps: false);
        var working = new CountingHandler();
        using var engine = new SessionEngine(new NoQuestionsUi(), [new FailingHandler(), working], "support.example.test", logger: logs.CreateLogger("SessionEngine"));
        await using var answers = new FrameSocket(await ScriptedStream.ClientAsync(writesFail: false));
        engine.Attach(answers);
        await engine.HandleAsync(new Frame { SessionAssigned = new SessionAssigned { SessionId = SessionId, OperatorName = "Sam" } }, timeout.Token);
        await engine.HandleAsync(new Frame { ViewerJoined = new ViewerJoined { SessionId = SessionId, ViewerId = "v1", DisplayName = "Sam", Permissions = { "view" } } }, timeout.Token);
        using var viewerKey = new E2EKeyPair();
        await engine.HandleAsync(new Frame { KeyExchange = new KeyExchange { SessionId = SessionId, ViewerId = "v1", EphemeralPublicKey = ByteString.CopyFrom(viewerKey.PublicKey) } }, timeout.Token);

        await engine.HandleAsync(new Frame { ViewerLeft = new ViewerLeft { SessionId = SessionId, ViewerId = "v1" } }, timeout.Token);

        Assert.Equal(1, working.Ready);
        Assert.Equal(1, working.Gone);
        Assert.Single(lines, l => l.Contains("FailingHandler failed (viewer ready)", StringComparison.Ordinal)); // once per session, not per payload
    }

    private sealed class FailingHandler : ISessionChannelHandler
    {
        public Task OnViewerReadyAsync(ISessionContext session, string viewerId, CancellationToken cancellationToken) => throw new InvalidOperationException("broken");

        public Task HandleAsync(ISessionContext session, string viewerId, SessionPayload payload, CancellationToken cancellationToken) => throw new InvalidOperationException("broken");

        public void OnViewerGone(string viewerId) => throw new InvalidOperationException("broken");
    }

    private sealed class CountingHandler : ISessionChannelHandler
    {
        public int Ready { get; private set; }

        public int Gone { get; private set; }

        public Task OnViewerReadyAsync(ISessionContext session, string viewerId, CancellationToken cancellationToken)
        {
            Ready++;
            return Task.CompletedTask;
        }

        public Task HandleAsync(ISessionContext session, string viewerId, SessionPayload payload, CancellationToken cancellationToken) => Task.CompletedTask;

        public void OnViewerGone(string viewerId) => Gone++;
    }

    [Fact]
    public async Task SendAsync_WhenTheConnectionJustBroke_DoesNotThrow()
    {
        // "Send file", chat and the clipboard timer send through the engine; an exception here crashed the client window.
        using var timeout = new CancellationTokenSource(Timeout);
        var lines = new System.Collections.Concurrent.ConcurrentQueue<string>();
        using var logs = new MKITS.SupportSuite.Agent.Core.Logging.LineLoggerProvider(lines.Enqueue, Microsoft.Extensions.Logging.LogLevel.Debug, timestamps: false);
        using var engine = new SessionEngine(new NoQuestionsUi(), [], "support.example.test", logger: logs.CreateLogger("SessionEngine"));
        await using var broken = new FrameSocket(await ScriptedStream.ClientAsync(writesFailAfter: 0));
        await using var answers = new FrameSocket(await ScriptedStream.ClientAsync(writesFail: false));
        engine.Attach(answers); // the key exchange's answer goes out on a working connection
        await engine.HandleAsync(new Frame { SessionAssigned = new SessionAssigned { SessionId = SessionId, OperatorName = "Sam" } }, timeout.Token);
        await engine.HandleAsync(new Frame { ViewerJoined = new ViewerJoined { SessionId = SessionId, ViewerId = "v1", DisplayName = "Sam", Permissions = { "view" } } }, timeout.Token);
        using var viewerKey = new E2EKeyPair();
        await engine.HandleAsync(new Frame { KeyExchange = new KeyExchange { SessionId = SessionId, ViewerId = "v1", EphemeralPublicKey = ByteString.CopyFrom(viewerKey.PublicKey) } }, timeout.Token);

        engine.Attach(broken); // then the connection breaks

        await engine.SendAsync("v1", new SessionPayload { ChatMessage = new ChatMessage { Text = "hello" } }, timeout.Token);

        Assert.Contains("DEBUG SessionEngine: Connection lost while sending ChatMessage; dropped", lines); // really sent, and dropped
    }

    [Fact]
    public async Task SendAsync_WhileTheViewersAreReset_CompletesWithoutThrowingOrHanging()
    {
        // The connection breaks in the middle of a send: the receive loop resets the viewers while one send holds the
        // viewer's lock and another waits for it. Disposing the lock there made the first throw and the second hang.
        using var timeout = new CancellationTokenSource(Timeout);
        using var engine = new SessionEngine(new NoQuestionsUi(), [], "support.example.test");
        await using var answers = new FrameSocket(await ScriptedStream.ClientAsync(writesFail: false));
        engine.Attach(answers);
        await engine.HandleAsync(new Frame { SessionAssigned = new SessionAssigned { SessionId = SessionId, OperatorName = "Sam" } }, timeout.Token);
        await engine.HandleAsync(new Frame { ViewerJoined = new ViewerJoined { SessionId = SessionId, ViewerId = "v1", DisplayName = "Sam", Permissions = { "view" } } }, timeout.Token);
        using var viewerKey = new E2EKeyPair();
        await engine.HandleAsync(new Frame { KeyExchange = new KeyExchange { SessionId = SessionId, ViewerId = "v1", EphemeralPublicKey = ByteString.CopyFrom(viewerKey.PublicKey) } }, timeout.Token);

        var stalled = new BlockingStream();
        await using var slow = new FrameSocket(WebSocket.CreateFromStream(stalled, new WebSocketCreationOptions()));
        engine.Attach(slow);
        var first = engine.SendAsync("v1", new SessionPayload { ChatMessage = new ChatMessage { Text = "one" } }, timeout.Token);
        await stalled.Writing.Task.WaitAsync(timeout.Token); // holds the viewer's lock now
        var second = engine.SendAsync("v1", new SessionPayload { ChatMessage = new ChatMessage { Text = "two" } }, timeout.Token);

        engine.ResetViewers();
        stalled.Release.SetResult();

        await first.WaitAsync(timeout.Token);
        await second.WaitAsync(timeout.Token); // the viewer has no keys any more: nothing sent, no exception, no hang
    }

    /// <summary>A stream whose first write blocks until released (a connection that stalls while sending).</summary>
    private sealed class BlockingStream : Stream
    {
        public TaskCompletionSource Writing { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);

        public TaskCompletionSource Release { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);

        public override bool CanRead => true;

        public override bool CanSeek => false;

        public override bool CanWrite => true;

        public override long Length => throw new NotSupportedException();

        public override long Position { get => throw new NotSupportedException(); set => throw new NotSupportedException(); }

        public override async ValueTask WriteAsync(ReadOnlyMemory<byte> buffer, CancellationToken cancellationToken = default)
        {
            Writing.TrySetResult();
            await Release.Task.WaitAsync(cancellationToken);
        }

        public override void Write(byte[] buffer, int offset, int count) => throw new NotSupportedException();

        public override int Read(byte[] buffer, int offset, int count) => 0;

        public override void Flush()
        {
        }

        public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();

        public override void SetLength(long value) => throw new NotSupportedException();
    }

    private sealed class NoQuestionsUi : IAgentUserInterface
    {
        public Task<bool> RequestConsentAsync(ConsentPrompt prompt, CancellationToken cancellationToken) => Task.FromResult(true);

        public void OnStatusChanged(AgentStatus status, string? detail)
        {
        }

        public void OnSupportersChanged(IReadOnlyList<string> displayNames)
        {
        }

        public void OnSecurityCode(string supporterDisplayName, string securityCode)
        {
        }
    }
}
