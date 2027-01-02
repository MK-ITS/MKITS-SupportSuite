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

    [Theory]
    [InlineData("Sam", "view", 1, false, true)]
    [InlineData("Sam", "view", 11, false, false)] // minutes: nobody comes back that late
    [InlineData("Eve", "view", 1, false, false)] // not the name the customer said yes to
    [InlineData("Sam", "shell", 1, false, false)] // more than was asked for
    [InlineData("Sam", "view", 1, true, true)] // the agent was away as well
    [InlineData("Sam", "view", 11, true, false)]
    public async Task AdHoc_SupporterComesBack_TheConsentHolds_ForWhatTheCustomerAllowed(string name, string permission, int minutes, bool agentAway, bool holds)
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

        var time = new ManualTime(DateTimeOffset.UnixEpoch);
        using var engine = new SessionEngine(new GrantingUi(), [], "support.example.test", requireConsent: true, timeProvider: time);
        engine.Attach(agentSocket);
        await engine.HandleAsync(new Frame { SessionAssigned = new SessionAssigned { SessionId = SessionId, OperatorName = "Sam" } }, timeout.Token);
        await engine.HandleAsync(Joined("v1"), timeout.Token);
        var request = new ConsentRequest { SessionId = SessionId, ViewerId = "v1", SupporterDisplayName = "Sam", RequestedPermissions = { "view" } };
        await engine.HandleAsync(new Frame { ConsentRequest = request }, timeout.Token);
        Assert.True((await server.ReceiveAsync(timeout.Token))?.ConsentResponse.Granted);

        if (agentAway)
        {
            engine.ResetViewers(); // it does not hear that the viewer left
        }
        else
        {
            await engine.HandleAsync(new Frame { ViewerLeft = new ViewerLeft { SessionId = SessionId, ViewerId = "v1" } }, timeout.Token);
        }

        time.Advance(TimeSpan.FromMinutes(minutes));
        var back = new ViewerJoined { SessionId = SessionId, ViewerId = "v2", DisplayName = name, Permissions = { permission }, PreviousViewerIds = { "v0", "v1" } };
        if (agentAway)
        {
            engine.ResetViewers(); // another loss does not make the old consent younger
        }

        await engine.HandleAsync(new Frame { ViewerJoined = back }, timeout.Token);
        using (var key = new E2EKeyPair())
        {
            await engine.HandleAsync(KeyExchangeFrom("v2", key), timeout.Token);
        }

        Assert.Equal(holds ? ["v2"] : [], engine.ReadyViewerIds);

        // Used up: the same claim for somebody else does not work.
        var claim = new ViewerJoined { SessionId = SessionId, ViewerId = "v3", DisplayName = "Sam", Permissions = { "view" }, PreviousViewerIds = { "v1" } };
        await engine.HandleAsync(new Frame { ViewerJoined = claim }, timeout.Token);
        using (var key = new E2EKeyPair())
        {
            await engine.HandleAsync(KeyExchangeFrom("v3", key), timeout.Token);
        }

        Assert.DoesNotContain("v3", engine.ReadyViewerIds);
    }

    private static Frame Joined(string viewerId) =>
        new() { ViewerJoined = new ViewerJoined { SessionId = SessionId, ViewerId = viewerId, DisplayName = "Sam", Permissions = { "view" } } };

    [Fact]
    public async Task ViewerLeavesWhileTheCustomerDecides_TheQuestionCloses_WithoutAnAnswer()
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

        var ui = new DialogUi();
        using var engine = new SessionEngine(ui, [], "support.example.test", requireConsent: true);
        engine.Attach(agentSocket);
        await engine.HandleAsync(new Frame { SessionAssigned = new SessionAssigned { SessionId = SessionId, OperatorName = "Sam" } }, timeout.Token);
        await engine.HandleAsync(new Frame { ConsentRequest = new ConsentRequest { SessionId = SessionId, ViewerId = "v1", SupporterDisplayName = "Sam" } }, timeout.Token);
        await ui.Asked.Task.WaitAsync(timeout.Token);
        Assert.True(CustomerQuestions.IsOpen); // supporters' input is paused while the dialog is open

        // The supporter's connection dropped: the dialog closes (a closed dialog reports "deny") and nothing is answered.
        await engine.HandleAsync(new Frame { ViewerLeft = new ViewerLeft { SessionId = SessionId, ViewerId = "v1" } }, timeout.Token);
        await ui.Closed.Task.WaitAsync(timeout.Token);
        for (var i = 0; i < 100 && CustomerQuestions.IsOpen; i++)
        {
            await Task.Delay(10, timeout.Token);
        }

        Assert.False(CustomerQuestions.IsOpen);

        // The next frame the server sees is the answer to the reconnected supporter's question.
        ui.AnswerNext = true;
        await engine.HandleAsync(new Frame { ConsentRequest = new ConsentRequest { SessionId = SessionId, ViewerId = "v2", SupporterDisplayName = "Sam" } }, timeout.Token);
        var first = await server.ReceiveAsync(timeout.Token);
        Assert.Equal("v2", first?.ConsentResponse.ViewerId);
        Assert.True(first!.ConsentResponse.Granted);
    }

    [Fact]
    public async Task ConsentDialogFails_IsDeclinedAtOnce_AndTheQuestionCloses()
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

        using var engine = new SessionEngine(new FailingUi(), [], "support.example.test", requireConsent: true);
        engine.Attach(agentSocket);
        await engine.HandleAsync(new Frame { SessionAssigned = new SessionAssigned { SessionId = SessionId, OperatorName = "Sam" } }, timeout.Token);
        await engine.HandleAsync(Joined("v1"), timeout.Token);
        await engine.HandleAsync(new Frame { ConsentRequest = new ConsentRequest { SessionId = SessionId, ViewerId = "v1", SupporterDisplayName = "Sam" } }, timeout.Token);

        // No access without a "yes" – and the supporter hears it now, not after the server's consent timeout.
        var answer = await server.ReceiveAsync(timeout.Token);
        Assert.Equal(Frame.BodyOneofCase.ConsentResponse, answer?.BodyCase);
        Assert.False(answer!.ConsentResponse.Granted);
        Assert.False(CustomerQuestions.IsOpen);

        // The declined viewer's key exchange is not answered: the next frame is the answer to another viewer's question.
        using (var viewerKey = new E2EKeyPair())
        {
            await engine.HandleAsync(KeyExchangeFrom("v1", viewerKey), timeout.Token);
        }

        await engine.HandleAsync(new Frame { ConsentRequest = new ConsentRequest { SessionId = SessionId, ViewerId = "v2", SupporterDisplayName = "Sam" } }, timeout.Token);
        var next = await server.ReceiveAsync(timeout.Token);
        Assert.Equal(Frame.BodyOneofCase.ConsentResponse, next?.BodyCase);
        Assert.Equal("v2", next!.ConsentResponse.ViewerId);
        Assert.False(next.ConsentResponse.Granted); // a cancellation that was not the question's own is answered too
        Assert.Empty(engine.ReadyViewerIds);
    }

    private static Frame KeyExchangeFrom(string viewerId, E2EKeyPair key) =>
        new() { KeyExchange = new KeyExchange { SessionId = SessionId, ViewerId = viewerId, EphemeralPublicKey = ByteString.CopyFrom(key.PublicKey) } };

    /// <summary>Like the real dialogs: stays open until answered, closes (reporting "deny") when its token is cancelled.</summary>
    private sealed class DialogUi : IAgentUserInterface
    {
        public TaskCompletionSource Asked { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);

        public TaskCompletionSource Closed { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);

        public bool AnswerNext { get; set; }

        public async Task<bool> RequestConsentAsync(ConsentPrompt prompt, CancellationToken cancellationToken)
        {
            if (AnswerNext)
            {
                return true;
            }

            Asked.TrySetResult();
            var closed = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
            await using var registration = cancellationToken.Register(() => closed.TrySetResult(false));
            var answer = await closed.Task;
            Closed.TrySetResult();
            return answer;
        }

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

    /// <summary>The consent dialog cannot be shown; a cancellation that is not the question's own counts as a failure too.</summary>
    private sealed class FailingUi : IAgentUserInterface
    {
        private int _calls;

        public Task<bool> RequestConsentAsync(ConsentPrompt prompt, CancellationToken cancellationToken)
        {
            if (Interlocked.Increment(ref _calls) == 1)
            {
                throw new InvalidOperationException("the window is gone");
            }

            throw new OperationCanceledException("a timeout inside the UI");
        }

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
