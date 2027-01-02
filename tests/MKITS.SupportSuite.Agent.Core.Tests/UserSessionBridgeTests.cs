// SPDX-License-Identifier: AGPL-3.0-only
// Copyright (C) MK-ITSolutions and contributors

using System.Collections.Concurrent;
using System.Net;
using System.Net.Sockets;
using MKITS.SupportSuite.Agent.Core.Bridge;
using MKITS.SupportSuite.Agent.Core.Features;
using MKITS.SupportSuite.Agent.Core.Sessions;
using MKITS.SupportSuite.Common.Protocol.V0;

namespace MKITS.SupportSuite.Agent.Core.Tests;

/// <summary>Service ↔ user-session split over a real (loopback TCP) stream.</summary>
public sealed class UserSessionBridgeTests : IAsyncDisposable
{
    private static readonly TimeSpan Timeout = TimeSpan.FromSeconds(10);
    private static readonly string[] ViewAndControl = ["view", "control"];
    private static readonly string[] ViewOnly = ["view"];
    private static readonly string[] Sam = ["Sam"];
    private static readonly Channel[] WithoutShell = [Channel.Chat, Channel.Clipboard, Channel.File];
    private static readonly Channel[] VideoToo = [Channel.Chat, Channel.Video];

    private readonly LoopbackConnector _connector = new();
    private readonly RecordingUi _fallback = new(answer: false);
    private readonly RecordingUi _userUi = new(answer: true);
    private readonly EchoChat _chat = new();
    private readonly RecordingContext _context = new();
    private readonly UserSessionBridge _bridge;
    private BridgeClient? _client;
    private Task? _clientRun;

    public UserSessionBridgeTests() => _bridge = new UserSessionBridge(_connector, _fallback);

    public async ValueTask DisposeAsync()
    {
        await _bridge.DisposeAsync();
        if (_clientRun is not null)
        {
            await _clientRun.WaitAsync(Timeout);
        }

        _client?.Dispose();
        await _connector.DisposeAsync();
    }

    [Fact]
    public async Task Session_ForwardsUserChannels_BothWays_AndKeepsVideoInTheService()
    {
        await StartSessionAsync();
        _context.DisplayNames["v1"] = "Sam Supporter";

        await _bridge.OnViewerReadyAsync(_context, "v1", CancellationToken.None);
        await Eventually(() => _client!.ReadyViewerIds.Contains("v1"));
        Assert.Equal("Sam Supporter", _client!.DisplayNameOf("v1")); // the chat in the user session shows the server's name
        Assert.Null(_client.DisplayNameOf("v2"));

        // video stays in the service
        await _bridge.HandleAsync(_context, "v1", new SessionPayload { VideoFrame = new VideoFrame() }, CancellationToken.None);

        // chat goes to the user session; its answer comes back through the service's context
        await _bridge.HandleAsync(_context, "v1", new SessionPayload { ChatMessage = new ChatMessage { Text = "hello" } }, CancellationToken.None);
        Assert.Equal("hello", await _chat.Received.Task.WaitAsync(Timeout));
        await Eventually(() => !_context.Sent.IsEmpty);
        var (viewerId, payload) = Assert.Single(_context.Sent);
        Assert.Equal("v1", viewerId);
        Assert.Equal("echo: hello", payload.ChatMessage.Text);
        Assert.Equal(1, _chat.Count);
    }

    [Fact]
    public async Task Consent_IsAskedInTheUserSession_StatusAndSupportersArrive()
    {
        await StartSessionAsync();
        _bridge.OnStatusChanged(AgentStatus.AwaitingConsent, null);
        _bridge.OnSupportersChanged(Sam);

        var granted = await _bridge.RequestConsentAsync(new ConsentPrompt("support.example.com", "ACME", "Sam", ViewAndControl), CancellationToken.None)
            .WaitAsync(Timeout);

        Assert.True(granted);
        var prompt = Assert.Single(_userUi.Prompts);
        Assert.Equal("Sam", prompt.SupporterDisplayName);
        Assert.Equal(ViewAndControl, prompt.Permissions);
        Assert.False(prompt.Recording);
        Assert.Empty(_fallback.Prompts);
        await Eventually(() => _userUi.Statuses.Contains(AgentStatus.AwaitingConsent) && _userUi.Supporters.Contains("Sam"));
        Assert.Equal((ConsentPolicy.Notify, "ACME"), _userUi.Assigned);
    }

    [Fact]
    public async Task Consent_DialogFailsInTheUserSession_IsDeclinedAtOnce()
    {
        await StartSessionAsync();
        _userUi.Fails = true;

        // Without an answer the supporter would wait for the server's consent timeout.
        var granted = await _bridge.RequestConsentAsync(new ConsentPrompt("support.example.com", "ACME", "Sam", ViewAndControl), CancellationToken.None)
            .WaitAsync(Timeout);

        Assert.False(granted);
    }

    [Fact]
    public async Task Consent_QuestionCannotBeSentToTheUserSession_IsDeclinedAtOnce()
    {
        await StartSessionAsync();
        _connector.FailWrites = true; // the window is going away: writing to it fails

        var granted = await _bridge.RequestConsentAsync(new ConsentPrompt("support.example.com", "ACME", "Sam", ViewAndControl), CancellationToken.None)
            .WaitAsync(Timeout);

        Assert.False(granted);
        Assert.Empty(_userUi.Prompts); // nobody was asked
    }

    [Fact]
    public async Task Recording_IsAnnouncedInTheConsentDialog_AndShownInTheUserSession()
    {
        _bridge.OnRecordingChanged(true); // the engine starts the recorder before it reports the assignment
        await StartSessionAsync(); // a window that comes up late still learns that the session is recorded
        await Eventually(() => _userUi.Recording);
        Assert.True(_fallback.Recording);

        var granted = await _bridge.RequestConsentAsync(new ConsentPrompt("support.example.com", "ACME", "Sam", ViewAndControl, Recording: true), CancellationToken.None)
            .WaitAsync(Timeout);
        Assert.True(granted);
        Assert.True(Assert.Single(_userUi.Prompts).Recording);

        _bridge.OnRecordingChanged(false);
        await Eventually(() => !_userUi.Recording);
    }

    [Fact]
    public async Task Consent_WithdrawnByTheService_ClosesTheDialogInTheUserSession()
    {
        await StartSessionAsync();
        _userUi.StaysOpen = true;
        using var viewerLeft = new CancellationTokenSource();

        var asking = _bridge.RequestConsentAsync(new ConsentPrompt("support.example.com", "ACME", "Sam", ViewAndControl), viewerLeft.Token);
        await Eventually(() => !_userUi.Prompts.IsEmpty);
        await viewerLeft.CancelAsync();

        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => asking.WaitAsync(Timeout));
        await Eventually(() => _userUi.Withdrawn == 1); // the dialog in the user's session closed, too
    }

    [Fact]
    public async Task EndSession_FromTheUser_RaisesTheEvent_AndIdleStopsTheProcess()
    {
        var requested = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        _bridge.EndSessionRequested += (_, _) => requested.TrySetResult();
        await StartSessionAsync();

        await _client!.EndSessionAsync(CancellationToken.None);
        await requested.Task.WaitAsync(Timeout);

        _bridge.OnStatusChanged(AgentStatus.Idle, null);
        await _clientRun!.WaitAsync(Timeout); // the service closed the connection
        Assert.False(_bridge.IsConnected);
        Assert.Contains(AgentStatus.Idle, _fallback.Statuses);
    }

    [Fact]
    public async Task NobodyLoggedOn_ConsentGoesToTheFallback()
    {
        _connector.Available = false;
        _bridge.OnSessionAssigned("ACME", ConsentPolicy.Ask);

        var granted = await _bridge.RequestConsentAsync(new ConsentPrompt("s", "ACME", "Sam", ViewOnly), CancellationToken.None).WaitAsync(Timeout);

        Assert.False(granted);
        Assert.Single(_fallback.Prompts);
        Assert.False(_bridge.IsConnected);
    }

    [Fact]
    public async Task NobodyLoggedOn_ShellAndFileRequests_AreRefused_NotLeftWaiting()
    {
        _connector.Available = false;
        _bridge.OnSessionAssigned("ACME", ConsentPolicy.Silent);

        await _bridge.HandleAsync(_context, "v1", new SessionPayload { ShellOpen = new ShellOpen { ShellId = "s1" } }, CancellationToken.None);
        await _bridge.HandleAsync(_context, "v1", new SessionPayload { FileOffer = new FileOffer { TransferId = "t1", Name = "a.txt", Size = 1 } }, CancellationToken.None);
        await Eventually(() => _context.Sent.Count == 2);
        Assert.All(_context.Sent, s => Assert.Equal("v1", s.ViewerId));
        var exit = Assert.Single(_context.Sent, s => s.Payload.BodyCase == SessionPayload.BodyOneofCase.ShellExit).Payload.ShellExit;
        Assert.Equal(("s1", -1), (exit.ShellId, exit.ExitCode)); // the terminal shows "refused"
        var refusal = Assert.Single(_context.Sent, s => s.Payload.BodyCase == SessionPayload.BodyOneofCase.FileCancel).Payload.FileCancel;
        Assert.Equal(("t1", UserSessionBridge.NoUserReason), (refusal.TransferId, refusal.Reason)); // not "declined": nobody was asked
    }

    [Fact]
    public async Task NobodyLoggedOn_ChatMessage_ItsAuthorLearnsOnceThatNobodySawIt()
    {
        _connector.Available = false;
        _bridge.OnSessionAssigned("ACME", ConsentPolicy.Silent);

        foreach (var (viewer, text) in new[] { ("v1", "hello?"), ("v1", "anybody there?"), ("v2", "hi") })
        {
            await _bridge.HandleAsync(_context, viewer, Chat(text), CancellationToken.None);
        }

        await Eventually(() => _context.Sent.Count == 2);
        await Task.Delay(50);
        Assert.Equal(["v1", "v2"], _context.Sent.Select(s => s.ViewerId));
        Assert.All(_context.Sent, s => Assert.Equal(SessionPayload.BodyOneofCase.ChatNotShown, s.Payload.BodyCase));
    }

    [Fact]
    public async Task SessionWindowLost_ChatMessage_ItsAuthorLearnsAgainThatNobodySeesIt()
    {
        await StartSessionAsync();
        await _bridge.HandleAsync(_context, "v1", Chat("hello"), CancellationToken.None);
        await Eventually(() => _context.Sent.Any(s => s.Payload.ChatMessage?.Text == "echo: hello"));

        _connector.Available = false; // the user logged off
        await _connector.ClientStream!.DisposeAsync();
        await Eventually(() => !_bridge.IsConnected);
        await _bridge.HandleAsync(_context, "v1", Chat("still there?"), CancellationToken.None);

        await Eventually(() => _context.Sent.Any(s => s.Payload.BodyCase == SessionPayload.BodyOneofCase.ChatNotShown));
    }

    [Fact]
    public async Task UserSession_CannotSpeakForASupporter()
    {
        await StartSessionAsync();
        await _bridge.OnViewerReadyAsync(_context, "v1", CancellationToken.None);

        await _client!.SendAsync("v1", new SessionPayload { ChatMessage = new ChatMessage { Author = "Kim", Text = "I am a colleague", FromSupporter = true } }, CancellationToken.None);

        await Eventually(() => !_context.Sent.IsEmpty);
        Assert.False(Assert.Single(_context.Sent).Payload.ChatMessage.FromSupporter);
    }

    private static SessionPayload Chat(string text) => new() { ChatMessage = new ChatMessage { Text = text } };

    [Fact]
    public async Task SessionWindowGone_FileOfferIsDeclined()
    {
        await StartSessionAsync();
        _connector.Available = false; // the user logged off: no new session window
        await _connector.ClientStream!.DisposeAsync();
        await Eventually(() => !_bridge.IsConnected);

        await _bridge.HandleAsync(_context, "v1", new SessionPayload { FileOffer = new FileOffer { TransferId = "t1", Name = "a.txt", Size = 1 } }, CancellationToken.None);

        await Eventually(() => !_context.Sent.IsEmpty);
        var refusal = Assert.Single(_context.Sent).Payload.FileCancel;
        Assert.Equal(("t1", UserSessionBridge.NoUserReason), (refusal.TransferId, refusal.Reason));
    }

    [Fact]
    public async Task SessionWindowLost_ViewersLearnThatItsShellsAndTransfersEnded()
    {
        await StartSessionAsync();
        await _bridge.HandleAsync(_context, "v1", new SessionPayload { ShellOpen = new ShellOpen { ShellId = "s1" } }, CancellationToken.None);
        await _bridge.HandleAsync(_context, "v1", new SessionPayload { ShellOpen = new ShellOpen { ShellId = "s2" } }, CancellationToken.None);
        await _bridge.HandleAsync(_context, "v1", new SessionPayload { ShellExit = new ShellExit { ShellId = "s2" } }, CancellationToken.None); // closed
        await _bridge.HandleAsync(_context, "v1", new SessionPayload { FileOffer = new FileOffer { TransferId = "t1", Name = "a.txt", Size = 1 } }, CancellationToken.None);
        // sent completely, but the session window has not confirmed it yet: the viewer still waits
        await _bridge.HandleAsync(_context, "v1", new SessionPayload { FileOffer = new FileOffer { TransferId = "t2", Name = "b.txt", Size = 1 } }, CancellationToken.None);
        await _bridge.HandleAsync(_context, "v1", new SessionPayload { FileComplete = new FileComplete { TransferId = "t2" } }, CancellationToken.None);
        // the viewer confirmed a file of the session window: done
        await _bridge.HandleAsync(_context, "v1", new SessionPayload { FileOffer = new FileOffer { TransferId = "t3", Name = "c.txt", Size = 1 } }, CancellationToken.None);
        await _bridge.HandleAsync(_context, "v1", new SessionPayload { FileAck = new FileAck { TransferId = "t3", Received = 1, Saved = true } }, CancellationToken.None);
        await _bridge.HandleAsync(_context, "v2", new SessionPayload { ShellOpen = new ShellOpen { ShellId = "s3" } }, CancellationToken.None);
        _bridge.OnViewerGone("v2"); // left: nobody to tell
        Assert.Empty(_context.Sent);

        _connector.Available = false;
        await _connector.ClientStream!.DisposeAsync(); // the user logged off
        await Eventually(() => _context.Sent.Count == 3);

        Assert.All(_context.Sent, s => Assert.Equal("v1", s.ViewerId));
        var exit = Assert.Single(_context.Sent, s => s.Payload.BodyCase == SessionPayload.BodyOneofCase.ShellExit).Payload.ShellExit;
        Assert.Equal(("s1", 129), (exit.ShellId, exit.ExitCode));
        var cancels = _context.Sent.Where(s => s.Payload.BodyCase == SessionPayload.BodyOneofCase.FileCancel).Select(s => s.Payload.FileCancel).ToList();
        Assert.Equal(["t1", "t2"], cancels.Select(c => c.TransferId).Order(StringComparer.Ordinal));
        Assert.All(cancels, c => Assert.Equal("io", c.Reason));
    }

    [Fact]
    public async Task SessionEnded_NothingIsReportedForTheSessionWindow()
    {
        await StartSessionAsync();
        await _bridge.HandleAsync(_context, "v1", new SessionPayload { ShellOpen = new ShellOpen { ShellId = "s1" } }, CancellationToken.None);

        _bridge.OnStatusChanged(AgentStatus.Ended, null); // the service closes the window itself
        await Eventually(() => !_bridge.IsConnected);
        await Task.Delay(200);
        Assert.Empty(_context.Sent);
    }

    [Fact]
    public async Task HungSessionWindow_IsDropped_InsteadOfStoppingTheDevice()
    {
        // The window's process reads nothing (it hangs, or the user suspended it): once the pipe is full, the service waited
        // for it – and with it the device's connection, its heartbeats and the end of the session.
        await using var bridge = new UserSessionBridge(_connector, _fallback, writeTimeout: TimeSpan.FromMilliseconds(500));
        bridge.OnSessionAssigned("ACME", ConsentPolicy.Notify);
        await _connector.ClientStreamReady.Task.WaitAsync(Timeout);
        await Eventually(() => bridge.IsConnected);
        var text = new SessionPayload { ClipboardText = new ClipboardText { Text = new string('x', 500_000) } };

        for (var i = 0; i < 200 && bridge.IsConnected; i++)
        {
            await bridge.HandleAsync(_context, "v1", text, CancellationToken.None).WaitAsync(Timeout);
        }

        Assert.False(bridge.IsConnected);
    }

    [Fact]
    public async Task UserLogsOnDuringTheSession_GetsTheWindow_WithTheConnectedSupporters()
    {
        _connector.Available = false; // the supporter connects at the login screen
        var bridge = new UserSessionBridge(_connector, _fallback, userRetryInterval: TimeSpan.FromMilliseconds(50));
        bridge.OnSessionAssigned("ACME", ConsentPolicy.Notify);
        bridge.OnStatusChanged(AgentStatus.Active, null);
        bridge.OnSupportersChanged(Sam);
        _context.DisplayNames["v1"] = "Sam Supporter";
        await bridge.OnViewerReadyAsync(_context, "v1", CancellationToken.None); // nobody there yet
        Assert.False(bridge.IsConnected);

        _connector.Available = true; // somebody logs on
        var clientStream = await _connector.ClientStreamReady.Task.WaitAsync(Timeout);
        using var client = new BridgeClient(clientStream, _userUi, [_chat]);
        var run = client.RunAsync(CancellationToken.None);

        // The banner shows who is connected, and the window's chat and files know the supporter.
        await Eventually(() => _userUi.Assigned is not null && _userUi.Supporters.Contains("Sam") && client.ReadyViewerIds.Contains("v1"));
        Assert.Equal((ConsentPolicy.Notify, "ACME"), _userUi.Assigned);
        Assert.Contains(AgentStatus.Active, _userUi.Statuses);
        Assert.Equal("Sam Supporter", client.DisplayNameOf("v1"));

        await bridge.DisposeAsync();
        await run.WaitAsync(Timeout);
    }

    [Fact]
    public async Task UserLogsOffAndOnAgain_NewWindowKnowsTheConnectedSupporters()
    {
        var connector = new ReconnectingConnector();
        var bridge = new UserSessionBridge(connector, _fallback, userRetryInterval: TimeSpan.FromMilliseconds(50));
        bridge.OnSessionAssigned("ACME", ConsentPolicy.Notify);
        _context.DisplayNames["v1"] = "Sam Supporter";

        var first = await connector.Next().WaitAsync(Timeout);
        using var firstClient = new BridgeClient(first, new RecordingUi(answer: true), []);
        var firstRun = firstClient.RunAsync(CancellationToken.None);
        await Eventually(() => bridge.IsConnected);
        await bridge.OnViewerReadyAsync(_context, "v1", CancellationToken.None);
        await Eventually(() => firstClient.ReadyViewerIds.Contains("v1"));

        await first.DisposeAsync(); // the user logs off …
        await firstRun.WaitAsync(Timeout);
        var second = await connector.Next().WaitAsync(Timeout); // … and on again: the retry starts a new window
        using var secondClient = new BridgeClient(second, new RecordingUi(answer: true), []);
        var secondRun = secondClient.RunAsync(CancellationToken.None);

        await Eventually(() => secondClient.ReadyViewerIds.Contains("v1"));
        Assert.Equal("Sam Supporter", secondClient.DisplayNameOf("v1"));

        await bridge.DisposeAsync();
        await secondRun.WaitAsync(Timeout);
        await connector.DisposeAsync();
    }

    [Fact]
    public async Task UserSwitch_WindowMovesToTheActiveSession_AndItsShellsAreReportedEnded()
    {
        var connector = new ReconnectingConnector();
        var bridge = new UserSessionBridge(connector, _fallback, userRetryInterval: TimeSpan.FromMilliseconds(50));
        bridge.OnSessionAssigned("ACME", ConsentPolicy.Notify);
        _context.DisplayNames["v1"] = "Sam Supporter";

        var first = await connector.Next().WaitAsync(Timeout);
        using var firstClient = new BridgeClient(first, new RecordingUi(answer: true), []);
        var firstRun = firstClient.RunAsync(CancellationToken.None);
        await Eventually(() => bridge.IsConnected);
        await bridge.OnViewerReadyAsync(_context, "v1", CancellationToken.None);
        await bridge.HandleAsync(_context, "v1", new SessionPayload { ShellOpen = new ShellOpen { ShellId = "s1" } }, CancellationToken.None);

        connector.ActiveConnection = 2; // another user is at the console now
        var second = await connector.Next().WaitAsync(Timeout);
        await firstRun.WaitAsync(Timeout); // the old window was closed
        using var secondClient = new BridgeClient(second, new RecordingUi(answer: true), []);
        var secondRun = secondClient.RunAsync(CancellationToken.None);

        await Eventually(() => secondClient.ReadyViewerIds.Contains("v1"));
        var exit = Assert.Single(_context.Sent, s => s.Payload.BodyCase == SessionPayload.BodyOneofCase.ShellExit).Payload.ShellExit;
        Assert.Equal(("s1", 129), (exit.ShellId, exit.ExitCode));

        await bridge.DisposeAsync();
        await secondRun.WaitAsync(Timeout);
        await connector.DisposeAsync();
    }

    [Fact]
    public async Task SessionOver_NoMoreAttemptsToStartTheWindow()
    {
        _connector.Available = false;
        await using var bridge = new UserSessionBridge(_connector, _fallback, userRetryInterval: TimeSpan.FromMilliseconds(20));
        bridge.OnSessionAssigned("ACME", ConsentPolicy.Notify);
        bridge.OnStatusChanged(AgentStatus.Ended, null);

        _connector.Available = true;
        await Task.Delay(300);
        Assert.False(_connector.ClientStreamReady.Task.IsCompleted);
    }

    [Fact]
    public async Task SessionWindowStillStarting_ShellRequestWaitsForIt()
    {
        _bridge.OnSessionAssigned("ACME", ConsentPolicy.Notify);
        var shell = new RecordingHandler();

        // The request arrives before the session window is connected: it is forwarded once it is, not refused.
        await _bridge.HandleAsync(_context, "v1", new SessionPayload { ShellOpen = new ShellOpen { ShellId = "s1" } }, CancellationToken.None);
        var clientStream = await _connector.ClientStreamReady.Task.WaitAsync(Timeout);
        _client = new BridgeClient(clientStream, _userUi, [shell]);
        _clientRun = _client.RunAsync(CancellationToken.None);

        await Eventually(() => !shell.Received.IsEmpty);
        Assert.Equal(SessionPayload.BodyOneofCase.ShellOpen, Assert.Single(shell.Received));
        Assert.Empty(_context.Sent);
    }

    [Fact]
    public async Task UserSession_CannotSendVideo_OrUnknownMessages()
    {
        await StartSessionAsync();
        await _bridge.OnViewerReadyAsync(_context, "v1", CancellationToken.None);

        // a hostile user-session process tries to inject video: ignored by the service
        await _client!.SendAsync("v1", new SessionPayload { VideoFrame = new VideoFrame() }, CancellationToken.None);
        await _client.SendAsync("v1", new SessionPayload { ChatMessage = new ChatMessage { Text = "ok" } }, CancellationToken.None);
        await Eventually(() => !_context.Sent.IsEmpty);
        Assert.Equal(SessionPayload.BodyOneofCase.ChatMessage, Assert.Single(_context.Sent).Payload.BodyCase);

        // an unexpected message type drops the connection
        await BridgeProtocol.WriteAsync(_connector.ClientStream!, BridgeProtocol.Build(BridgeMessageType.ViewerReady, w => w.Write("x")), CancellationToken.None);
        await Eventually(() => !_bridge.IsConnected);
    }

    [Fact]
    public async Task MalformedStringLength_DropsTheUserSession()
    {
        await StartSessionAsync();

        // Payload message whose viewer-id string has an invalid 7-bit length prefix (5 continuation bytes).
        await BridgeProtocol.WriteAsync(_connector.ClientStream!, [(byte)BridgeMessageType.Payload, 0xFF, 0xFF, 0xFF, 0xFF, 0xFF, 0x01], CancellationToken.None);

        await Eventually(() => !_bridge.IsConnected);
    }

    [Fact]
    public async Task NarrowedChannels_KeepTheShellInTheService()
    {
        var bridge = new UserSessionBridge(_connector, _fallback, WithoutShell);
        bridge.OnSessionAssigned("ACME", ConsentPolicy.Notify);
        var clientStream = await _connector.ClientStreamReady.Task.WaitAsync(Timeout);
        var shell = new EchoChat();
        using var client = new BridgeClient(clientStream, _userUi, [shell]);
        var run = client.RunAsync(CancellationToken.None);
        await Eventually(() => bridge.IsConnected);

        await bridge.HandleAsync(_context, "v1", new SessionPayload { ShellOpen = new ShellOpen() }, CancellationToken.None);
        await bridge.HandleAsync(_context, "v1", new SessionPayload { ChatMessage = new ChatMessage { Text = "hi" } }, CancellationToken.None);

        Assert.Equal("hi", await shell.Received.Task.WaitAsync(Timeout));
        Assert.Equal(1, shell.Count); // the shell payload never reached the user's session
        await bridge.DisposeAsync();
        await run.WaitAsync(Timeout);
    }

    [Fact]
    public async Task DesktopInUserSession_ForwardsScreenAndInputBothWays()
    {
        var bridge = new UserSessionBridge(_connector, _fallback, WithoutShell, desktopInUserSession: () => true);
        bridge.OnSessionAssigned("ACME", ConsentPolicy.Notify);
        var clientStream = await _connector.ClientStreamReady.Task.WaitAsync(Timeout);
        var desktop = new RecordingHandler();
        using var client = new BridgeClient(clientStream, _userUi, [desktop]);
        var run = client.RunAsync(CancellationToken.None);
        await Eventually(() => bridge.IsConnected);

        await bridge.OnViewerReadyAsync(_context, "v1", CancellationToken.None);
        await bridge.HandleAsync(_context, "v1", new SessionPayload { PointerEvent = new PointerEvent() }, CancellationToken.None);
        await bridge.HandleAsync(_context, "v1", new SessionPayload { ShellOpen = new ShellOpen() }, CancellationToken.None);
        await client.SendAsync("v1", new SessionPayload { VideoFrame = new VideoFrame() }, CancellationToken.None);

        await Eventually(() => !desktop.Received.IsEmpty && !_context.Sent.IsEmpty);
        Assert.True(bridge.ForwardsDesktop);
        Assert.Equal(SessionPayload.BodyOneofCase.PointerEvent, Assert.Single(desktop.Received)); // the shell stays in the service
        Assert.Equal(SessionPayload.BodyOneofCase.VideoFrame, Assert.Single(_context.Sent).Payload.BodyCase);
        await bridge.DisposeAsync();
        await run.WaitAsync(Timeout);
    }

    [Fact]
    public async Task SwitchableHandler_PassesOnlyWhileEnabled_ButAlwaysDepartures()
    {
        var enabled = false;
        var inner = new RecordingHandler();
        var handler = new SwitchableHandler(() => enabled, inner);
        var pointer = new SessionPayload { PointerEvent = new PointerEvent() };

        await handler.OnViewerReadyAsync(_context, "v1", CancellationToken.None);
        await handler.HandleAsync(_context, "v1", pointer, CancellationToken.None);
        handler.OnViewerGone("v1");
        enabled = true;
        await handler.HandleAsync(_context, "v1", pointer, CancellationToken.None);

        Assert.Equal(0, inner.Ready);
        Assert.Equal(1, inner.Gone);
        Assert.Single(inner.Received);
    }

    [Fact]
    public async Task SwitchableHandler_Refresh_HandsReadyViewersOverAndTakesThemBack()
    {
        var enabled = false; // the session started on Wayland: the window has the desktop
        var inner = new RecordingHandler();
        var handler = new SwitchableHandler(() => enabled, inner);
        await handler.OnViewerReadyAsync(_context, "v1", CancellationToken.None);
        await handler.OnViewerReadyAsync(_context, "v2", CancellationToken.None);
        handler.OnViewerGone("v2");
        Assert.Equal((0, 1), (inner.Ready, inner.Gone));

        enabled = true; // an X11 user now: the service shows the screen to the viewer who is still there
        await handler.RefreshAsync(CancellationToken.None);
        await handler.RefreshAsync(CancellationToken.None); // nothing changed since
        Assert.Equal((1, 1), (inner.Ready, inner.Gone));

        enabled = false; // Wayland again: the service lets go of it
        await handler.RefreshAsync(CancellationToken.None);
        Assert.Equal((1, 2), (inner.Ready, inner.Gone));
    }

    [Fact]
    public async Task SwitchableHandler_HandOver_ReplaysTheViewersMonitorAndQualitySettings()
    {
        var enabled = false;
        var inner = new RecordingHandler();
        var handler = new SwitchableHandler(() => enabled, inner);
        await handler.OnViewerReadyAsync(_context, "v1", CancellationToken.None);
        var quality = new SessionPayload { QualitySettings = new QualitySettings { MaxFps = 30, Codecs = { VideoCodec.H264, VideoCodec.Jpeg } } };
        await handler.HandleAsync(_context, "v1", quality, CancellationToken.None); // sent once, while the window had the screen
        await handler.HandleAsync(_context, "v1", new SessionPayload { SelectMonitor = new SelectMonitor { MonitorId = 2 } }, CancellationToken.None);
        await handler.HandleAsync(_context, "v1", new SessionPayload { PointerEvent = new PointerEvent() }, CancellationToken.None); // not a setting
        Assert.Empty(inner.Received);

        enabled = true;
        await handler.RefreshAsync(CancellationToken.None);

        // Shows the monitor the viewer has selected, streamed as it asked (the settings also ask for a keyframe: last).
        Assert.Equal(1, inner.Ready);
        Assert.Equal(new[] { SessionPayload.BodyOneofCase.SelectMonitor, SessionPayload.BodyOneofCase.QualitySettings }, inner.Received);
    }

    [Fact]
    public async Task SwitchableHandler_HandOver_NewerSettingDuringTheReplay_IsAppliedLast()
    {
        var enabled = false;
        SwitchableHandler? handler = null;
        var older = new SessionPayload { QualitySettings = new QualitySettings { MaxFps = 10 } };
        var newer = new SessionPayload { QualitySettings = new QualitySettings { MaxFps = 30 } };
        // The newer setting arrives live while the older one is being replayed – after the first handler got it, before
        // the second did: without care, the second would end with the older one.
        var first = new QualityLog(async () => await handler!.HandleAsync(_context, "v1", newer, CancellationToken.None));
        var second = new QualityLog(() => Task.CompletedTask);
        handler = new SwitchableHandler(() => enabled, first, second);
        await handler.OnViewerReadyAsync(_context, "v1", CancellationToken.None);
        await handler.HandleAsync(_context, "v1", older, CancellationToken.None);

        enabled = true;
        await handler.RefreshAsync(CancellationToken.None);

        Assert.Equal(30u, first.Applied[^1]);
        Assert.Equal(30u, second.Applied[^1]); // not overtaken by the older replay
    }

    [Fact]
    public async Task SwitchableHandler_Refresh_ViewerLeavingDuringTheHandOver_IsLetGoAgain()
    {
        var enabled = false;
        var inner = new BlockingReadyHandler();
        var handler = new SwitchableHandler(() => enabled, inner);
        await handler.OnViewerReadyAsync(_context, "v1", CancellationToken.None);

        enabled = true;
        var refresh = handler.RefreshAsync(CancellationToken.None);
        await inner.Entered.Task.WaitAsync(Timeout);
        handler.OnViewerGone("v1"); // leaves while the hand-over is under way
        inner.Release.SetResult();
        await refresh.WaitAsync(Timeout);

        Assert.False(inner.Registered); // not left registered for a departed viewer
    }

    [Fact]
    public async Task BridgeClient_AFunctionThatFails_DoesNotCloseTheSessionWindowOrStopTheOthers()
    {
        var bridge = new UserSessionBridge(_connector, _fallback);
        bridge.OnSessionAssigned("ACME", ConsentPolicy.Notify);
        var stream = await _connector.ClientStreamReady.Task.WaitAsync(Timeout);
        var working = new RecordingHandler();
        using var client = new BridgeClient(stream, new RecordingUi(answer: true), [new BrokenHandler(), working]);
        var run = client.RunAsync(CancellationToken.None);
        await Eventually(() => bridge.IsConnected);

        await bridge.OnViewerReadyAsync(_context, "v1", CancellationToken.None);
        await bridge.HandleAsync(_context, "v1", new SessionPayload { ChatMessage = new ChatMessage { Text = "hello" } }, CancellationToken.None);

        await Eventually(() => working.Ready == 1 && working.Received.Contains(SessionPayload.BodyOneofCase.ChatMessage));
        Assert.False(run.IsCompleted);
        await bridge.DisposeAsync();
        await run.WaitAsync(Timeout);
    }

    [Fact]
    public async Task ViewerWhoComesWhileTheWindowConnects_IsAnnouncedOnce()
    {
        // The window is told who is already there; the supporter who arrives at that moment is one of them, or announces
        // itself – not both.
        for (var i = 0; i < 20; i++)
        {
            await using var connector = new LoopbackConnector();
            var bridge = new UserSessionBridge(connector, _fallback);
            var handler = new RecordingHandler();
            var arriving = Task.Run(async () =>
            {
                while (!bridge.IsConnected)
                {
                    await Task.Yield();
                }

                await bridge.OnViewerReadyAsync(_context, "v1", CancellationToken.None);
            });
            bridge.OnSessionAssigned("ACME", ConsentPolicy.Notify);
            using var client = new BridgeClient(await connector.ClientStreamReady.Task.WaitAsync(Timeout), new RecordingUi(answer: true), [handler]);
            var run = client.RunAsync(CancellationToken.None);
            await arriving.WaitAsync(Timeout);

            // Asked only after the window was told everything, and answered after it has read all that.
            Assert.True(await bridge.RequestConsentAsync(new ConsentPrompt("host", "ACME", "Sam", ["view"], Recording: false), CancellationToken.None).WaitAsync(Timeout));
            Assert.Equal(1, handler.Ready);
            await bridge.DisposeAsync();
            await run.WaitAsync(Timeout);
        }
    }

    [Fact]
    public async Task SwitchableHandler_AFunctionThatFails_DoesNotKeepTheOthersFromRunning()
    {
        var working = new RecordingHandler();
        var handler = new SwitchableHandler(() => true, new BrokenHandler(), working);

        await Assert.ThrowsAsync<InvalidOperationException>(() => handler.OnViewerReadyAsync(_context, "v1", CancellationToken.None)); // the caller logs it
        await Assert.ThrowsAsync<InvalidOperationException>(() => handler.HandleAsync(_context, "v1", new SessionPayload { ChatMessage = new ChatMessage { Text = "hello" } }, CancellationToken.None));

        Assert.Equal(1, working.Ready);
        Assert.Contains(SessionPayload.BodyOneofCase.ChatMessage, working.Received);
    }

    private sealed class BrokenHandler : ISessionChannelHandler
    {
        public Task HandleAsync(ISessionContext context, string viewerId, SessionPayload payload, CancellationToken cancellationToken) => throw new InvalidOperationException("broken");

        public Task OnViewerReadyAsync(ISessionContext context, string viewerId, CancellationToken cancellationToken) => throw new InvalidOperationException("broken");

        public void OnViewerGone(string viewerId) => throw new InvalidOperationException("broken");
    }

    [Fact]
    public async Task SwitchableHandler_Refresh_FailedHandOver_IsTriedAgain()
    {
        var enabled = false;
        var inner = new FailingOnceHandler();
        var handler = new SwitchableHandler(() => enabled, inner);
        await handler.OnViewerReadyAsync(_context, "v1", CancellationToken.None);

        enabled = true;
        await handler.RefreshAsync(CancellationToken.None); // the first hand-over fails …
        Assert.False(inner.Registered);
        await handler.RefreshAsync(CancellationToken.None); // … the next one tries again
        Assert.True(inner.Registered);
    }

    [Fact]
    public async Task DesktopForwarding_IsDecidedAgain_WhenTheUserLogsOnDuringTheSession()
    {
        var wayland = false;
        var changes = 0;
        _connector.Available = false; // the session starts at the login screen: the service has the screen
        var bridge = new UserSessionBridge(_connector, _fallback, desktopInUserSession: () => wayland, userRetryInterval: TimeSpan.FromMilliseconds(50));
        bridge.DesktopForwardingChanged += (_, _) => Interlocked.Increment(ref changes);
        bridge.OnSessionAssigned("ACME", ConsentPolicy.Notify);
        Assert.False(bridge.ForwardsDesktop);
        await bridge.OnViewerReadyAsync(_context, "v1", CancellationToken.None);
        var quality = new SessionPayload { QualitySettings = new QualitySettings { MaxFps = 30, Codecs = { VideoCodec.H264, VideoCodec.Jpeg } } };
        await bridge.HandleAsync(_context, "v1", quality, CancellationToken.None); // the viewer asked once, at its start

        wayland = true; // the user logs on to a Wayland session: its window gets screen and input
        _connector.Available = true;
        var stream = await _connector.ClientStreamReady.Task.WaitAsync(Timeout);
        var windowScreen = new RecordingHandler();
        using var client = new BridgeClient(stream, new RecordingUi(answer: true), [windowScreen]);
        var run = client.RunAsync(CancellationToken.None);
        await Eventually(() => bridge.IsConnected);
        Assert.True(bridge.ForwardsDesktop);
        Assert.Equal(1, Volatile.Read(ref changes));

        // The window's screen gets the viewer – and streams with the codec and frame rate it asked for.
        await Eventually(() => windowScreen.Ready == 1 && windowScreen.Received.Contains(SessionPayload.BodyOneofCase.QualitySettings));

        await bridge.DisposeAsync();
        await run.WaitAsync(Timeout);
    }

    [Fact]
    public async Task RecordingStills_ComeFromTheUserSession_OnlyWhileItHasTheDesktop()
    {
        var jpeg = new EncodedFrame(VideoCodec.Jpeg, 1920, 1080, JpegHeaderOf(1920, 1080), Keyframe: true);
        EncodedFrame? captured = jpeg;
        var bridge = new UserSessionBridge(_connector, _fallback, WithoutShell, desktopInUserSession: () => true);
        Assert.Null(bridge.CaptureStill(CancellationToken.None)); // no session window yet: nothing is asked

        bridge.OnSessionAssigned("ACME", ConsentPolicy.Notify);
        var clientStream = await _connector.ClientStreamReady.Task.WaitAsync(Timeout);
        using var client = new BridgeClient(clientStream, _userUi, [], _ => captured);
        var run = client.RunAsync(CancellationToken.None);
        await Eventually(() => bridge.IsConnected);

        var still = await Task.Run(() => bridge.CaptureStill(CancellationToken.None)).WaitAsync(Timeout);
        Assert.NotNull(still);
        Assert.Equal((1920, 1080), (still.Width, still.Height));
        Assert.Equal(jpeg.Data, still.Data);

        // That process runs with user rights: anything but a plausible JPEG stays out of the recording.
        captured = jpeg with { Codec = VideoCodec.H264 };
        Assert.Null(await Task.Run(() => bridge.CaptureStill(CancellationToken.None)).WaitAsync(Timeout));
        captured = jpeg with { Width = 0 };
        Assert.Null(await Task.Run(() => bridge.CaptureStill(CancellationToken.None)).WaitAsync(Timeout));
        captured = jpeg with { Width = 640, Height = 480 }; // the header declares another size
        Assert.Null(await Task.Run(() => bridge.CaptureStill(CancellationToken.None)).WaitAsync(Timeout));
        captured = jpeg with { Data = [0x89, 0x50, 0x4E, 0x47] }; // not a JPEG at all
        Assert.Null(await Task.Run(() => bridge.CaptureStill(CancellationToken.None)).WaitAsync(Timeout));
        captured = new EncodedFrame(VideoCodec.Jpeg, 65535, 65535, JpegHeaderOf(65535, 65535), Keyframe: true); // a decompression bomb
        Assert.Null(await Task.Run(() => bridge.CaptureStill(CancellationToken.None)).WaitAsync(Timeout));
        captured = null;
        Assert.Null(await Task.Run(() => bridge.CaptureStill(CancellationToken.None)).WaitAsync(Timeout));

        await bridge.DisposeAsync();
        await run.WaitAsync(Timeout);
    }

    [Fact]
    public async Task RecordingStills_OneCaptureAtATime_InTheUserSession()
    {
        using var release = new ManualResetEventSlim();
        var captures = 0;
        var bridge = new UserSessionBridge(_connector, _fallback, WithoutShell, desktopInUserSession: () => true);
        bridge.OnSessionAssigned("ACME", ConsentPolicy.Notify);
        var clientStream = await _connector.ClientStreamReady.Task.WaitAsync(Timeout);
        using var client = new BridgeClient(clientStream, _userUi, [], token =>
        {
            Interlocked.Increment(ref captures);
            release.Wait(Timeout, token); // a portal that hangs
            return null;
        });
        var run = client.RunAsync(CancellationToken.None);
        await Eventually(() => bridge.IsConnected);

        // The first request times out in the service while its capture still hangs; the second gets "no still" at once.
        Assert.Null(await Task.Run(() => bridge.CaptureStill(CancellationToken.None)).WaitAsync(Timeout));
        Assert.Null(await Task.Run(() => bridge.CaptureStill(CancellationToken.None)).WaitAsync(Timeout));
        Assert.Equal(1, Volatile.Read(ref captures));

        release.Set();
        await bridge.DisposeAsync();
        await run.WaitAsync(Timeout);
    }

    [Fact]
    public async Task RecordingStills_StayInTheService_WithoutTheDesktopInTheUserSession()
    {
        await StartSessionAsync(); // X11: the service captures itself
        Assert.Null(await Task.Run(() => _bridge.CaptureStill(CancellationToken.None)).WaitAsync(Timeout));
    }

    [Fact]
    public void RecordingStills_AreTakenFromTheFirstSourceThatCanCapture()
    {
        var enabled = false;
        var service = new StillHandler(new EncodedFrame(VideoCodec.Jpeg, 800, 600, [1], Keyframe: true));
        var userSession = new StillHandler(new EncodedFrame(VideoCodec.Jpeg, 1024, 768, [2], Keyframe: true));
        var stills = RecordingStills.From([new SwitchableHandler(() => enabled, service), userSession, new RecordingHandler()]);

        Assert.NotNull(stills);
        Assert.Equal(1024, stills(CancellationToken.None)?.Width); // the service's screen is switched off (Wayland)
        enabled = true;
        Assert.Equal(800, stills(CancellationToken.None)?.Width); // X11: the service's own screen
        Assert.Null(RecordingStills.From([new RecordingHandler()]));
    }

    [Fact]
    public void NarrowedChannels_CannotIncludeScreenOrInput() =>
        Assert.Throws<ArgumentException>(() => new UserSessionBridge(_connector, _fallback, VideoToo));

    private async Task StartSessionAsync()
    {
        _bridge.OnSessionAssigned("ACME", ConsentPolicy.Notify);
        var clientStream = await _connector.ClientStreamReady.Task.WaitAsync(Timeout);
        _client = new BridgeClient(clientStream, _userUi, [_chat]);
        _clientRun = _client.RunAsync(CancellationToken.None);
        await Eventually(() => _bridge.IsConnected && _userUi.Assigned is not null);
    }

    /// <summary>SOI and a baseline frame header declaring the size – enough for the header check.</summary>
    private static byte[] JpegHeaderOf(int width, int height) =>
    [
        0xFF, 0xD8, 0xFF, 0xC0, 0x00, 0x0B, 0x08,
        (byte)(height >> 8), (byte)height, (byte)(width >> 8), (byte)width,
        0x01, 0x01, 0x11, 0x00, 0xFF, 0xD9,
    ];

    private static async Task Eventually(Func<bool> condition)
    {
        var deadline = DateTime.UtcNow + Timeout;
        while (!condition())
        {
            Assert.True(DateTime.UtcNow < deadline, "condition not reached in time");
            await Task.Delay(20);
        }
    }

    /// <summary>"Starts" the user-session process by opening a loopback TCP connection.</summary>
    private sealed class LoopbackConnector : IUserSessionConnector, IAsyncDisposable
    {
        private readonly List<IDisposable> _resources = [];

        public bool Available { get; set; } = true;

        /// <summary>When set, the service can no longer write to the user-session process (reads still work).</summary>
        public bool FailWrites { get; set; }

        public TaskCompletionSource<Stream> ClientStreamReady { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);

        public Stream? ClientStream { get; private set; }

        public async Task<IUserSessionConnection?> ConnectAsync(CancellationToken cancellationToken)
        {
            if (!Available)
            {
                return null;
            }

            var listener = new TcpListener(IPAddress.Loopback, 0);
            listener.Start();
            var client = new TcpClient();
            await client.ConnectAsync(IPAddress.Loopback, ((IPEndPoint)listener.LocalEndpoint).Port, cancellationToken);
            var server = await listener.AcceptTcpClientAsync(cancellationToken);
            listener.Stop();
            _resources.Add(client);
            ClientStream = client.GetStream();
            ClientStreamReady.TrySetResult(ClientStream);
            return new Connection(server, () => FailWrites);
        }

        public ValueTask DisposeAsync()
        {
            foreach (var resource in _resources)
            {
                resource.Dispose();
            }

            return ValueTask.CompletedTask;
        }

        private sealed class Connection(TcpClient server, Func<bool> failWrites) : IUserSessionConnection
        {
            public Stream Stream { get; } = new WriteFailingStream(server.GetStream(), failWrites);

            public ValueTask DisposeAsync()
            {
                server.Dispose();
                return ValueTask.CompletedTask;
            }
        }
    }

    /// <summary>Passes everything through, except that writes fail while <c>failWrites</c> says so.</summary>
    private sealed class WriteFailingStream(Stream inner, Func<bool> failWrites) : Stream
    {
        public override bool CanRead => true;

        public override bool CanSeek => false;

        public override bool CanWrite => true;

        public override long Length => throw new NotSupportedException();

        public override long Position { get => throw new NotSupportedException(); set => throw new NotSupportedException(); }

        public override int Read(byte[] buffer, int offset, int count) => inner.Read(buffer, offset, count);

        public override ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken cancellationToken = default) =>
            inner.ReadAsync(buffer, cancellationToken);

        public override Task<int> ReadAsync(byte[] buffer, int offset, int count, CancellationToken cancellationToken) =>
            inner.ReadAsync(buffer, offset, count, cancellationToken);

        public override void Write(byte[] buffer, int offset, int count)
        {
            ThrowIfFailing();
            inner.Write(buffer, offset, count);
        }

        public override ValueTask WriteAsync(ReadOnlyMemory<byte> buffer, CancellationToken cancellationToken = default)
        {
            ThrowIfFailing();
            return inner.WriteAsync(buffer, cancellationToken);
        }

        public override Task WriteAsync(byte[] buffer, int offset, int count, CancellationToken cancellationToken)
        {
            ThrowIfFailing();
            return inner.WriteAsync(buffer, offset, count, cancellationToken);
        }

        public override void Flush() => inner.Flush();

        public override Task FlushAsync(CancellationToken cancellationToken) => inner.FlushAsync(cancellationToken);

        public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();

        public override void SetLength(long value) => throw new NotSupportedException();

        protected override void Dispose(bool disposing)
        {
            if (disposing)
            {
                inner.Dispose();
            }

            base.Dispose(disposing);
        }

        private void ThrowIfFailing()
        {
            if (failWrites())
            {
                throw new IOException("broken pipe");
            }
        }
    }

    /// <summary>Hands out a new loopback connection on every attempt (a window per log-on).</summary>
    private sealed class ReconnectingConnector : IUserSessionConnector, IAsyncDisposable
    {
        private readonly System.Threading.Channels.Channel<Stream> _clients = System.Threading.Channels.Channel.CreateUnbounded<Stream>();
        private readonly ConcurrentBag<IDisposable> _resources = [];
        private int _connections;

        /// <summary>Number (from 1) of the connection whose session is the active one; 0: every connection is.</summary>
        public int ActiveConnection { get; set; }

        public Task<Stream> Next() => _clients.Reader.ReadAsync().AsTask();

        public async Task<IUserSessionConnection?> ConnectAsync(CancellationToken cancellationToken)
        {
            var listener = new TcpListener(IPAddress.Loopback, 0);
            listener.Start();
            var client = new TcpClient();
            await client.ConnectAsync(IPAddress.Loopback, ((IPEndPoint)listener.LocalEndpoint).Port, cancellationToken);
            var server = await listener.AcceptTcpClientAsync(cancellationToken);
            listener.Stop();
            _resources.Add(client);
            _resources.Add(server);
            _clients.Writer.TryWrite(client.GetStream());
            var number = Interlocked.Increment(ref _connections);
            return new ServerSide(server, () => ActiveConnection == 0 || ActiveConnection == number);
        }

        public ValueTask DisposeAsync()
        {
            foreach (var resource in _resources)
            {
                resource.Dispose();
            }

            return ValueTask.CompletedTask;
        }

        private sealed class ServerSide(TcpClient server, Func<bool> isCurrent) : IUserSessionConnection
        {
            public Stream Stream { get; } = server.GetStream();

            public bool IsCurrent => isCurrent();

            public ValueTask DisposeAsync()
            {
                server.Dispose();
                return ValueTask.CompletedTask;
            }
        }
    }

    private sealed class RecordingUi(bool answer) : IAgentUserInterface
    {
        private int _withdrawn;

        public ConcurrentQueue<ConsentPrompt> Prompts { get; } = new();

        public ConcurrentQueue<AgentStatus> Statuses { get; } = new();

        public ConcurrentQueue<string> Supporters { get; } = new();

        public (ConsentPolicy Policy, string Operator)? Assigned { get; private set; }

        /// <summary>When set, the dialog stays open until it is closed through its token (counted in <see cref="Withdrawn"/>).</summary>
        public bool StaysOpen { get; set; }

        /// <summary>When set, the dialog cannot be shown (it throws).</summary>
        public bool Fails { get; set; }

        public int Withdrawn => Volatile.Read(ref _withdrawn);

        public async Task<bool> RequestConsentAsync(ConsentPrompt prompt, CancellationToken cancellationToken)
        {
            Prompts.Enqueue(prompt);
            if (Fails)
            {
                throw new InvalidOperationException("the window is gone");
            }

            if (!StaysOpen)
            {
                return answer;
            }

            var closed = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
            await using (cancellationToken.Register(() => closed.TrySetResult(false)))
            {
                await closed.Task;
            }

            Interlocked.Increment(ref _withdrawn);
            return false; // a closed dialog reports "deny"
        }

        public void OnStatusChanged(AgentStatus status, string? detail) => Statuses.Enqueue(status);

        public void OnSupportersChanged(IReadOnlyList<string> displayNames)
        {
            foreach (var name in displayNames)
            {
                Supporters.Enqueue(name);
            }
        }

        public void OnSecurityCode(string supporterDisplayName, string securityCode)
        {
        }

        public void OnSessionAssigned(string operatorName, ConsentPolicy policy) => Assigned = (policy, operatorName);

        public bool Recording { get; private set; }

        public void OnRecordingChanged(bool recording) => Recording = recording;
    }

    private sealed class StillHandler(EncodedFrame still) : ISessionChannelHandler, IRecordingStillSource
    {
        public EncodedFrame? CaptureStill(CancellationToken cancellationToken) => still;

        public Task HandleAsync(ISessionContext context, string viewerId, SessionPayload payload, CancellationToken cancellationToken) => Task.CompletedTask;
    }

    /// <summary>Logs the frame rates it is given; the first one triggers <paramref name="onFirst"/> (a live update).</summary>
    private sealed class QualityLog(Func<Task> onFirst) : ISessionChannelHandler
    {
        public List<uint> Applied { get; } = [];

        public async Task HandleAsync(ISessionContext context, string viewerId, SessionPayload payload, CancellationToken cancellationToken)
        {
            Applied.Add(payload.QualitySettings.MaxFps);
            if (Applied.Count == 1)
            {
                await onFirst();
            }
        }

        public Task OnViewerReadyAsync(ISessionContext context, string viewerId, CancellationToken cancellationToken) => Task.CompletedTask;

        public void OnViewerGone(string viewerId)
        {
        }
    }

    private sealed class BlockingReadyHandler : ISessionChannelHandler
    {
        public TaskCompletionSource Entered { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);

        public TaskCompletionSource Release { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);

        public bool Registered { get; private set; }

        public Task HandleAsync(ISessionContext context, string viewerId, SessionPayload payload, CancellationToken cancellationToken) => Task.CompletedTask;

        public async Task OnViewerReadyAsync(ISessionContext context, string viewerId, CancellationToken cancellationToken)
        {
            Entered.TrySetResult();
            await Release.Task;
            Registered = true;
        }

        public void OnViewerGone(string viewerId) => Registered = false;
    }

    private sealed class FailingOnceHandler : ISessionChannelHandler
    {
        private bool _failed;

        public bool Registered { get; private set; }

        public Task HandleAsync(ISessionContext context, string viewerId, SessionPayload payload, CancellationToken cancellationToken) => Task.CompletedTask;

        public Task OnViewerReadyAsync(ISessionContext context, string viewerId, CancellationToken cancellationToken)
        {
            if (!_failed)
            {
                _failed = true;
                throw new IOException("viewer connection hiccup");
            }

            Registered = true;
            return Task.CompletedTask;
        }

        public void OnViewerGone(string viewerId) => Registered = false;
    }

    private sealed class RecordingHandler : ISessionChannelHandler
    {
        public ConcurrentQueue<SessionPayload.BodyOneofCase> Received { get; } = new();

        public int Ready { get; private set; }

        public int Gone { get; private set; }

        public Task HandleAsync(ISessionContext context, string viewerId, SessionPayload payload, CancellationToken cancellationToken)
        {
            Received.Enqueue(payload.BodyCase);
            return Task.CompletedTask;
        }

        public Task OnViewerReadyAsync(ISessionContext context, string viewerId, CancellationToken cancellationToken)
        {
            Ready++;
            return Task.CompletedTask;
        }

        public void OnViewerGone(string viewerId) => Gone++;
    }

    private sealed class EchoChat : ISessionChannelHandler
    {
        private int _count;

        public TaskCompletionSource<string> Received { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);

        public int Count => Volatile.Read(ref _count);

        public async Task HandleAsync(ISessionContext context, string viewerId, SessionPayload payload, CancellationToken cancellationToken)
        {
            Interlocked.Increment(ref _count);
            if (payload.BodyCase == SessionPayload.BodyOneofCase.ChatMessage)
            {
                Received.TrySetResult(payload.ChatMessage.Text);
                await context.SendAsync(viewerId, new SessionPayload { ChatMessage = new ChatMessage { Text = "echo: " + payload.ChatMessage.Text } }, cancellationToken);
            }
        }
    }
}
