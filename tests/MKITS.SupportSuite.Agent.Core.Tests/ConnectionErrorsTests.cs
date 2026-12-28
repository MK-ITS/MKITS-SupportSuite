// SPDX-License-Identifier: AGPL-3.0-only
// Copyright (C) MK-ITSolutions and contributors

using System.Net.Sockets;
using System.Net.WebSockets;
using System.Security.Authentication;
using MKITS.SupportSuite.Agent.Core.Sessions;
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
