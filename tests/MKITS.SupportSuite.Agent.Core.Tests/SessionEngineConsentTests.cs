// SPDX-License-Identifier: AGPL-3.0-only
// Copyright (C) MK-ITSolutions and contributors

using System.Net;
using System.Net.Sockets;
using System.Net.WebSockets;
using Google.Protobuf;
using MKITS.SupportSuite.Agent.Core.Sessions;
using MKITS.SupportSuite.Common.Crypto;
using MKITS.SupportSuite.Common.Protocol.V0;
using MKITS.SupportSuite.Common.Transport;

namespace MKITS.SupportSuite.Agent.Core.Tests;

/// <summary>
/// The agent's own consent check (security review F8): a server that announces a viewer and starts its key exchange
/// without asking the customer gets no keys in an ad-hoc session. A real WebSocket pair over loopback plays the server.
/// </summary>
[Collection(CustomerQuestionsGroup.Name)]
public sealed class SessionEngineConsentTests
{
    private const string SessionId = "11111111-2222-3333-4444-555555555555";
    private static readonly TimeSpan Timeout = TimeSpan.FromSeconds(10);

    [Fact]
    public async Task AdHoc_KeyExchangeBeforeTheCustomersConsent_IsNotAnswered()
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

        var ui = new GrantingUi();
        using var engine = new SessionEngine(ui, [], "support.example.test", requireConsent: true);
        engine.Attach(agentSocket);
        await engine.HandleAsync(new Frame { SessionAssigned = new SessionAssigned { SessionId = SessionId, OperatorName = "Sam" } }, timeout.Token);
        await engine.HandleAsync(Joined("v1"), timeout.Token);

        // A rogue server skips the question: the agent answers nothing.
        using (var rogue = new E2EKeyPair())
        {
            await engine.HandleAsync(KeyExchangeFrom("v1", rogue), timeout.Token);
        }

        // Once the customer allowed the viewer, the next frame is the consent answer – nothing was sent before it.
        await engine.HandleAsync(new Frame { ConsentRequest = new ConsentRequest { SessionId = SessionId, ViewerId = "v1", SupporterDisplayName = "Sam" } }, timeout.Token);
        var first = await server.ReceiveAsync(timeout.Token);
        Assert.Equal(Frame.BodyOneofCase.ConsentResponse, first?.BodyCase);
        Assert.True(first!.ConsentResponse.Granted);

        using var viewerKey = new E2EKeyPair();
        await engine.HandleAsync(KeyExchangeFrom("v1", viewerKey), timeout.Token);
        var answer = await server.ReceiveAsync(timeout.Token);
        Assert.Equal(Frame.BodyOneofCase.KeyExchange, answer?.BodyCase);
        Assert.Equal("v1", answer!.KeyExchange.ViewerId);
        Assert.Single(engine.ReadyViewerIds);
    }

    [Fact]
    public async Task PermanentDevice_FollowsTheServersPolicy_WithoutItsOwnQuestion()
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

        // Notify/silent policies are applied by the server; the device agent cannot know them on its own.
        using var engine = new SessionEngine(new GrantingUi(), [], "support.example.test");
        engine.Attach(agentSocket);
        await engine.HandleAsync(new Frame { SessionAssigned = new SessionAssigned { SessionId = SessionId, OperatorName = "Sam" } }, timeout.Token);
        await engine.HandleAsync(Joined("v1"), timeout.Token);
        using var viewerKey = new E2EKeyPair();
        await engine.HandleAsync(KeyExchangeFrom("v1", viewerKey), timeout.Token);

        var answer = await server.ReceiveAsync(timeout.Token);
        Assert.Equal(Frame.BodyOneofCase.KeyExchange, answer?.BodyCase);
    }

    private static Frame Joined(string viewerId) =>
        new() { ViewerJoined = new ViewerJoined { SessionId = SessionId, ViewerId = viewerId, DisplayName = "Sam", Permissions = { "view" } } };

    private static Frame KeyExchangeFrom(string viewerId, E2EKeyPair key) =>
        new() { KeyExchange = new KeyExchange { SessionId = SessionId, ViewerId = viewerId, EphemeralPublicKey = ByteString.CopyFrom(key.PublicKey) } };

    private sealed class GrantingUi : IAgentUserInterface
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
