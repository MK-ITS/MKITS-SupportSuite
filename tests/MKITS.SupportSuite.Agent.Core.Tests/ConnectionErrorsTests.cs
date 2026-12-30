// SPDX-License-Identifier: AGPL-3.0-only
// Copyright (C) MK-ITSolutions and contributors

using System.Net.Sockets;
using System.Net.WebSockets;
using System.Security.Authentication;
using MKITS.SupportSuite.Agent.Core.Sessions;
using MKITS.SupportSuite.Common.Protocol;
using MKITS.SupportSuite.Common.Protocol.V0;
using MKITS.SupportSuite.Common.Transport;

namespace MKITS.SupportSuite.Agent.Core.Tests;

public sealed class ConnectionErrorsTests
{
    [Fact]
    public void Classify_TlsFailureAnywhereInTheChain_IsACertificateProblem()
    {
        // As ClientWebSocket reports an untrusted or not yet valid certificate (wrong date on the customer's computer).
        var tls = new WebSocketException("Unable to connect", new HttpRequestException("SSL failed", new AuthenticationException("remote certificate invalid")));
        var refused = new WebSocketException("Unable to connect", new HttpRequestException("refused", new SocketException((int)SocketError.ConnectionRefused)));

        Assert.Equal(ConnectionErrors.CertificateInvalid, ConnectionErrors.Classify(tls));
        Assert.Equal(ConnectionErrors.ServerUnreachable, ConnectionErrors.Classify(refused));
        Assert.Equal(ConnectionErrors.ServerUnreachable, ConnectionErrors.Classify(new IOException("reset")));
    }

    [Theory]
    [InlineData("wrapped", ConnectionErrors.CertificateInvalid)]
    [InlineData("bare", ConnectionErrors.CertificateInvalid)] // a connector that does not wrap the TLS failure
    [InlineData("host", ConnectionErrors.ServerUnreachable)]
    [InlineData("dropped", ConnectionErrors.ServerUnreachable)] // connected, then gone before any answer: not a refused code
    [InlineData("after-hello", ConnectionErrors.ServerUnreachable)] // gone after the HelloAck: not AUTH_FAILED
    [InlineData("send-fails", ConnectionErrors.ServerUnreachable)] // broke while sending: returned, not thrown
    public async Task AdHocSession_ThatCannotConnect_TellsTheCustomerWhy(string failure, string expected)
    {
        var ui = new RecordingUi();
        var options = new AgentSessionOptions
        {
            ServerUri = new Uri("https://support.example.test/"),
            Code = "12345678",
            Machine = new MachineInfo { MachineName = "pc" },
            Platform = "windows",
        };
        await using var session = new AgentSession(options, new FailingConnector(failure), ui, []);

        var result = await session.RunAsync(CancellationToken.None);

        Assert.Equal(expected, result.ErrorCode);
        Assert.False(AgentSessionOptions.NeedsNewCode(result.ErrorCode));
        Assert.Equal((AgentStatus.Ended, expected), ui.Statuses.Last());
    }

    [Fact]
    public async Task AdHocSession_ConnectionThatBreaksWhileAnsweringAPing_EndsWithoutThrowing()
    {
        // The server's Ping arrives, the connection breaks, the Pong cannot be sent: that used to throw out of RunAsync
        // (an unhandled exception in the client window). It is a lost connection now.
        var ui = new RecordingUi();
        var options = new AgentSessionOptions
        {
            ServerUri = new Uri("https://support.example.test/"),
            Code = "12345678",
            Machine = new MachineInfo { MachineName = "pc" },
            Platform = "windows",
        };
        var connector = new SequenceConnector(() => ScriptedStream.ClientAsync(
            writesFailAfter: 3,
            new Frame { HelloAck = new HelloAck() },
            new Frame { AuthResult = new AuthResult { Ok = true, PeerId = "agent", ResumeToken = "resume" } },
            new Frame { Ping = new Ping { TimestampMs = 1 } }));
        await using var session = new AgentSession(options, connector, ui, []);

        var result = await session.RunAsync(CancellationToken.None);

        Assert.Contains(ui.Statuses, s => s.Item1 == AgentStatus.Reconnecting);
        Assert.Equal(AgentStatus.Ended, ui.Statuses.Last().Item1);
        Assert.NotNull(result.ErrorCode); // lost before a session was assigned: it cannot be resumed
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task AdHocSession_EndedByTheCustomerWhileConnecting_EndsNormally(bool reconnecting)
    {
        // The cancellation left RunAsync as an exception: the window went on saying "connecting" with "End" disabled, and
        // the terminal client crashed.
        var ui = new RecordingUi();
        var options = new AgentSessionOptions
        {
            ServerUri = new Uri("https://support.example.test/"),
            Code = "12345678",
            Machine = new MachineInfo { MachineName = "pc" },
            Platform = "windows",
        };
        var connector = new HangingConnector(reconnecting);
        await using var session = new AgentSession(options, connector, ui, []);

        var run = session.RunAsync(CancellationToken.None);
        await connector.Hanging.WaitAsync(TimeSpan.FromSeconds(10));
        await session.EndAsync().WaitAsync(TimeSpan.FromSeconds(10));
        var result = await run.WaitAsync(TimeSpan.FromSeconds(10));

        Assert.True(result.Succeeded);
        Assert.Equal((AgentStatus.Ended, "ended_by_customer"), ui.Statuses.Last());
        Assert.Equal(reconnecting, ui.Statuses.Contains((AgentStatus.Reconnecting, null)));
        Assert.Equal(reconnecting, session.WasConnected);
        await session.EndAsync(); // e.g. the button and the closing window: harmless
    }

    [Fact]
    public async Task AdHocSession_EndedWhileSendingHangs_EndsWithinTheLimit()
    {
        // A dead connection the computer has not noticed yet: the send buffer is full, nothing fails and nothing gets out.
        var ui = new RecordingUi();
        var options = new AgentSessionOptions
        {
            ServerUri = new Uri("https://support.example.test/"),
            Code = "12345678",
            Machine = new MachineInfo { MachineName = "pc" },
            Platform = "windows",
        };
        using var socket = new StalledWebSocket(
            sendsBeforeStall: 2, // Hello and Authenticate
            new Frame { HelloAck = new HelloAck() },
            new Frame { AuthResult = new AuthResult { Ok = true, PeerId = "agent", ResumeToken = "resume" } },
            new Frame { SessionAssigned = new SessionAssigned { SessionId = "11111111-1111-1111-1111-111111111111", OperatorName = "Sam" } });
        await using var session = new AgentSession(options, new SequenceConnector(() => Task.FromResult<WebSocket>(socket)), ui, []);

        var run = session.RunAsync(CancellationToken.None);
        await socket.AllDelivered.WaitAsync(TimeSpan.FromSeconds(10));
        await session.EndAsync().WaitAsync(AgentSession.EndTimeout + TimeSpan.FromSeconds(10));

        Assert.True(socket.SendStalled);
        Assert.True((await run.WaitAsync(TimeSpan.FromSeconds(10))).Succeeded);
        Assert.Equal((AgentStatus.Ended, "ended_by_customer"), ui.Statuses.Last());
    }

    /// <summary>Delivers its frames, then neither receives nor sends anything – and reports no error.</summary>
    private sealed class StalledWebSocket(int sendsBeforeStall, params Frame[] frames) : WebSocket
    {
        private readonly TaskCompletionSource _allDelivered = new(TaskCreationOptions.RunContinuationsAsynchronously);
        private int _received;
        private int _sent;

        /// <summary>The client handled every frame and waits for the next one.</summary>
        public Task AllDelivered => _allDelivered.Task;

        public bool SendStalled { get; private set; }

        public override WebSocketCloseStatus? CloseStatus => null;

        public override string? CloseStatusDescription => null;

        public override WebSocketState State => WebSocketState.Open;

        public override string? SubProtocol => null;

        public override void Abort()
        {
        }

        public override Task CloseAsync(WebSocketCloseStatus closeStatus, string? statusDescription, CancellationToken cancellationToken) => Task.CompletedTask;

        public override Task CloseOutputAsync(WebSocketCloseStatus closeStatus, string? statusDescription, CancellationToken cancellationToken) => Task.CompletedTask;

        public override void Dispose()
        {
        }

        public override async Task<WebSocketReceiveResult> ReceiveAsync(ArraySegment<byte> buffer, CancellationToken cancellationToken)
        {
            if (_received == frames.Length)
            {
                _allDelivered.TrySetResult();
                await Task.Delay(Timeout.Infinite, cancellationToken);
            }

            var bytes = FrameCodec.Encode(frames[_received++]);
            bytes.CopyTo(buffer.AsSpan());
            return new WebSocketReceiveResult(bytes.Length, WebSocketMessageType.Binary, endOfMessage: true);
        }

        public override Task SendAsync(ArraySegment<byte> buffer, WebSocketMessageType messageType, bool endOfMessage, CancellationToken cancellationToken)
        {
            if (Interlocked.Increment(ref _sent) <= sendsBeforeStall)
            {
                return Task.CompletedTask;
            }

            SendStalled = true;
            return Task.Delay(Timeout.Infinite, cancellationToken);
        }
    }

    /// <summary>Connects once if asked to (that connection breaks after the session was assigned); otherwise never.</summary>
    private sealed class HangingConnector(bool connectOnce) : IWebSocketConnector
    {
        private readonly TaskCompletionSource _hanging = new(TaskCreationOptions.RunContinuationsAsynchronously);
        private bool _connect = connectOnce;

        public Task Hanging => _hanging.Task;

        public async Task<WebSocket> ConnectAsync(Uri uri, CancellationToken cancellationToken)
        {
            if (_connect)
            {
                _connect = false;
                return await ScriptedStream.ClientAsync(
                    false,
                    new Frame { HelloAck = new HelloAck() },
                    new Frame { AuthResult = new AuthResult { Ok = true, PeerId = "agent", ResumeToken = "resume" } },
                    new Frame { SessionAssigned = new SessionAssigned { SessionId = "11111111-1111-1111-1111-111111111111", OperatorName = "Sam" } });
            }

            _hanging.TrySetResult();
            await Task.Delay(Timeout.Infinite, cancellationToken);
            throw new InvalidOperationException("never reached");
        }
    }

    private sealed class SequenceConnector(Func<Task<WebSocket>> next) : IWebSocketConnector
    {
        public Task<WebSocket> ConnectAsync(Uri uri, CancellationToken cancellationToken) => next();
    }

    private sealed class FailingConnector(string failure) : IWebSocketConnector
    {
        public Task<WebSocket> ConnectAsync(Uri uri, CancellationToken cancellationToken) => failure switch
        {
            // A WebSocket over a stream that ends at once: the Hello goes out, no answer ever comes.
            "dropped" => Task.FromResult(WebSocket.CreateFromStream(new MemoryStream(), new WebSocketCreationOptions())),
            "after-hello" => ScriptedStream.ClientAsync(false, new Frame { HelloAck = new HelloAck() }),
            "send-fails" => ScriptedStream.ClientAsync(true),
            "wrapped" => throw new WebSocketException("Unable to connect", new HttpRequestException("SSL failed", new AuthenticationException("untrusted root"))),
            "bare" => throw new AuthenticationException("untrusted root"),
            _ => throw new WebSocketException("Unable to connect", new HttpRequestException("no such host", new SocketException((int)SocketError.HostNotFound))),
        };
    }

    private sealed class RecordingUi : IAgentUserInterface
    {
        public List<(AgentStatus, string?)> Statuses { get; } = [];

        public Task<bool> RequestConsentAsync(ConsentPrompt prompt, CancellationToken cancellationToken) => Task.FromResult(false);

        public void OnStatusChanged(AgentStatus status, string? detail) => Statuses.Add((status, detail));

        public void OnSupportersChanged(IReadOnlyList<string> displayNames)
        {
        }

        public void OnSecurityCode(string supporterDisplayName, string securityCode)
        {
        }
    }
}
