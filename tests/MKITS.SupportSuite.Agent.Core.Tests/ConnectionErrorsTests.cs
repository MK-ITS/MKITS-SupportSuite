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
    [InlineData(true, ConnectionErrors.CertificateInvalid)]
    [InlineData(false, ConnectionErrors.ServerUnreachable)]
    public async Task AdHocSession_ThatCannotConnect_TellsTheCustomerWhy(bool certificate, string expected)
    {
        var ui = new RecordingUi();
        var options = new AgentSessionOptions
        {
            ServerUri = new Uri("https://support.example.test/"),
            Code = "12345678",
            Machine = new MachineInfo { MachineName = "pc" },
            Platform = "windows",
        };
        await using var session = new AgentSession(options, new FailingConnector(certificate), ui, []);

        var result = await session.RunAsync(CancellationToken.None);

        Assert.Equal(expected, result.ErrorCode);
        Assert.Equal((AgentStatus.Ended, expected), ui.Statuses.Last());
    }

    private sealed class FailingConnector(bool certificate) : IWebSocketConnector
    {
        public Task<WebSocket> ConnectAsync(Uri uri, CancellationToken cancellationToken) =>
            throw (certificate
                ? new WebSocketException("Unable to connect", new HttpRequestException("SSL failed", new AuthenticationException("untrusted root")))
                : new WebSocketException("Unable to connect", new HttpRequestException("no such host", new SocketException((int)SocketError.HostNotFound))));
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
