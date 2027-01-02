// SPDX-License-Identifier: AGPL-3.0-only
// Copyright (C) MK-ITSolutions and contributors

using System.Collections.Concurrent;
using System.Security.Cryptography;
using Google.Protobuf;
using Microsoft.AspNetCore.Identity;
using Microsoft.Extensions.DependencyInjection;
using MKITS.SupportSuite.Agent.Core.Devices;
using MKITS.SupportSuite.Agent.Core.Sessions;
using MKITS.SupportSuite.Common.Crypto;
using MKITS.SupportSuite.Common.Protocol;
using MKITS.SupportSuite.Common.Protocol.V0;
using MKITS.SupportSuite.Common.Viewer;
using MKITS.SupportSuite.Server.Features.Devices;
using MKITS.SupportSuite.Server.Features.Identity;
using MKITS.SupportSuite.Server.Features.Relay;
using MKITS.SupportSuite.Server.Features.Sessions;
using MKITS.SupportSuite.Server.Tests.TestSupport;
using MKITS.SupportSuite.Viewer.Core.Sessions;
using EchoChatHandler = MKITS.SupportSuite.Server.Tests.Features.AgentEndToEndTests.EchoChatHandler;
using MemoryIdentityStore = MKITS.SupportSuite.Server.Tests.Features.DeviceAgentEndToEndTests.MemoryIdentityStore;
using RecordingUi = MKITS.SupportSuite.Server.Tests.Features.AgentEndToEndTests.RecordingUi;
using WireStatus = MKITS.SupportSuite.Common.Protocol.V0.SessionStatus;

namespace MKITS.SupportSuite.Server.Tests.Features;

/// <summary>The native viewer core (<see cref="ViewerSession"/>) against the real relay and the real agent core.</summary>
public sealed class NativeViewerEndToEndTests : IAsyncLifetime, IDisposable
{
    private static readonly TimeSpan Timeout = AgentEndToEndTests.Timeout;
    private static readonly Uri PublicServer = new("https://support.example.test");

    private readonly MkitsWebApplicationFactory _factory = new();
    private readonly CancellationTokenSource _stop = new();
    private Guid _supporterId;

    private SessionService Sessions => _factory.Services.GetRequiredService<SessionService>();

    private DeviceService Devices => _factory.Services.GetRequiredService<DeviceService>();

    public async Task InitializeAsync()
    {
        _ = _factory.Server;
        await using var scope = _factory.Services.CreateAsyncScope();
        var users = scope.ServiceProvider.GetRequiredService<UserManager<MkitsUser>>();
        var supporter = new MkitsUser { Id = Guid.NewGuid(), UserName = "sam", Email = "sam@example.test", DisplayName = "Sam Supporter" };
        Assert.True((await users.CreateAsync(supporter, "a long test passphrase")).Succeeded);
        _supporterId = supporter.Id;
    }

    public async Task DisposeAsync() => await _stop.CancelAsync();

    public void Dispose()
    {
        _stop.Dispose();
        _factory.Dispose();
    }

    [Fact]
    public async Task AdHoc_ConsentKeyExchange_SameSecurityCode_ChatBothWays_AndSupporterEnds()
    {
        var created = (await Sessions.CreateAdHocAsync(_supporterId, null)).Session!;
        var ui = new RecordingUi(grant: true);
        var chat = new EchoChatHandler();
        await using var agent = new AgentSession(AgentOptions(created.Code), new TestServerConnector(_factory.Server), ui, [chat]);
        var agentRun = agent.RunAsync(CancellationToken.None);
        await ui.WaitForStatusAsync(AgentStatus.WaitingForSupporter);

        var events = new ViewerEvents();
        await using var viewer = Viewer(await LinkAsync(created.SessionId), events);
        var viewerRun = viewer.RunAsync(CancellationToken.None);

        // Both sides derived the same keys: the codes the supporter and the customer compare are equal.
        var code = await events.Ready.Task.WaitAsync(Timeout);
        Assert.Equal(await ui.SecurityCode.Task.WaitAsync(Timeout), code);
        Assert.True(viewer.IsReady);
        Assert.False(string.IsNullOrEmpty(viewer.ViewerId));
        Assert.Contains(WireStatus.Active, events.Statuses);
        Assert.Equal(WireStatus.Active, viewer.Status);

        Assert.True(await viewer.SendAsync(Chat("Hello from the app"), CancellationToken.None));
        Assert.Equal("Hello from the app", await chat.Received.Task.WaitAsync(Timeout));
        Assert.Equal("echo: Hello from the app", (await events.FirstPayload.Task.WaitAsync(Timeout)).ChatMessage.Text);

        await viewer.EndAsync(CancellationToken.None);
        var result = await viewerRun.WaitAsync(Timeout);
        Assert.True(result.Succeeded);
        Assert.Equal(SessionEndReasons.EndedBySupporter, result.EndReason);
        Assert.Equal(WireStatus.Ended, events.Statuses.Last());
        Assert.False(viewer.IsReady);
        Assert.True((await agentRun.WaitAsync(Timeout)).Succeeded);
    }

    [Fact]
    public async Task ConnectionLoss_ViewerComesBack_WithNewKeys_AndTheCustomerIsNotAskedAgain()
    {
        var created = (await Sessions.CreateAdHocAsync(_supporterId, null)).Session!;
        var ui = new RecordingUi(grant: true);
        var chat = new EchoChatHandler();
        await using var agent = new AgentSession(AgentOptions(created.Code), new TestServerConnector(_factory.Server), ui, [chat]);
        var agentRun = agent.RunAsync(CancellationToken.None);
        await ui.WaitForStatusAsync(AgentStatus.WaitingForSupporter);

        var events = new ViewerEvents();
        var connector = new TestServerConnector(_factory.Server, "198.51.100.40");
        await using var viewer = new ViewerSession(await LinkAsync(created.SessionId), connector, events, "linux");
        var viewerRun = viewer.RunAsync(CancellationToken.None);
        await events.Ready.Task.WaitAsync(Timeout);
        var firstId = viewer.ViewerId;

        connector.LastSocket!.Abort(); // the supporter's Wi-Fi is gone for a moment

        await events.WaitForReadyAsync(2);
        Assert.Equal(1, events.Reconnects);
        Assert.NotEqual(firstId, viewer.ViewerId);
        Assert.True(await viewer.SendAsync(Chat("back again"), CancellationToken.None));
        Assert.Equal("back again", await chat.Received.Task.WaitAsync(Timeout));
        Assert.Single(ui.Prompts);

        await viewer.EndAsync(CancellationToken.None);
        Assert.Equal(SessionEndReasons.EndedBySupporter, (await viewerRun.WaitAsync(Timeout)).EndReason);
        Assert.True((await agentRun.WaitAsync(Timeout)).Succeeded);
    }

    [Fact]
    public async Task SecondWindow_HasControl_AndTheFirstCanTakeItBack_AndBothSeeTheChat()
    {
        var created = (await Sessions.CreateAdHocAsync(_supporterId, null)).Session!;
        var ui = new RecordingUi(grant: true);
        await using var agent = new AgentSession(AgentOptions(created.Code), new TestServerConnector(_factory.Server), ui, [new EchoChatHandler()]);
        var agentRun = agent.RunAsync(CancellationToken.None);
        await ui.WaitForStatusAsync(AgentStatus.WaitingForSupporter);
        var (firstEvents, secondEvents) = (new ViewerEvents(), new ViewerEvents());
        await using var first = new ViewerSession(await LinkAsync(created.SessionId), new TestServerConnector(_factory.Server), firstEvents, "linux");
        var firstRun = first.RunAsync(CancellationToken.None);
        await firstEvents.WaitForControlAsync(true);

        await using var second = new ViewerSession(await LinkAsync(created.SessionId), new TestServerConnector(_factory.Server), secondEvents, "linux");
        var secondRun = second.RunAsync(CancellationToken.None);
        await secondEvents.WaitForControlAsync(true);
        await firstEvents.WaitForControlAsync(false);
        Assert.True(firstEvents.Participants.Last().TakenOverBy?.SameUser);

        await first.TakeControlAsync(CancellationToken.None);
        await firstEvents.WaitForControlAsync(true);
        await secondEvents.WaitForControlAsync(false);

        // What one of them writes to the customer, the other one sees too – under the server's name, not the claimed one.
        var name = Assert.Single(secondEvents.Participants.Last().Others).Name;
        Assert.True(await first.SendAsync(new SessionPayload { ChatMessage = new ChatMessage { Author = "Somebody else", Text = "please restart" } }, CancellationToken.None));
        var passedOn = await secondEvents.WaitForSupporterChatAsync();
        Assert.Equal((name, "please restart"), (passedOn.Author, passedOn.Text));
        Assert.DoesNotContain(firstEvents.Payloads, p => p.ChatMessage?.FromSupporter == true);

        await first.EndAsync(CancellationToken.None);
        await Task.WhenAll(firstRun, secondRun, agentRun).WaitAsync(Timeout);
    }

    [Fact]
    public async Task PermanentDevice_SignedKeyExchange_IsVerifiedAgainstTheEnrolledKey()
    {
        var groupId = (await Devices.CreateGroupAsync(_supporterId, "Customer A", null, DeviceConsentPolicy.Silent, false)).Id!.Value;
        Assert.Null(await Devices.SetPermissionAsync(_supporterId, groupId, _supporterId, DevicePermissions.All));
        var token = (await Devices.CreateTokenAsync(_supporterId, groupId, null, TimeSpan.FromDays(1), 1))!;

        var ui = new RecordingUi(grant: true);
        var chat = new EchoChatHandler();
        await using var agent = new DeviceAgent(DeviceOptions(token.Token), new TestServerConnector(_factory.Server), new MemoryIdentityStore(), ui, [chat]);
        var agentRun = agent.RunAsync(_stop.Token);
        await ui.WaitForStatusAsync(AgentStatus.Idle);
        var deviceId = Assert.IsType<Guid>(agent.DeviceId);

        var (sessionId, error) = await _factory.Services.GetRequiredService<DeviceSessionLauncher>().OpenAsync(_supporterId, isAdmin: false, deviceId);
        Assert.Null(error);
        var link = await LinkAsync(sessionId!.Value, await Devices.GetPublicKeyAsync(deviceId));
        Assert.NotNull(link.DeviceKey);

        var events = new ViewerEvents();
        await using var viewer = Viewer(link, events);
        var viewerRun = viewer.RunAsync(CancellationToken.None);

        Assert.Equal(await ui.SecurityCode.Task.WaitAsync(Timeout), await events.Ready.Task.WaitAsync(Timeout));
        Assert.Empty(events.Errors);
        Assert.True(await viewer.SendAsync(Chat("hello device"), CancellationToken.None));
        Assert.Equal("hello device", await chat.Received.Task.WaitAsync(Timeout));

        await viewer.EndAsync(CancellationToken.None);
        Assert.Equal(SessionEndReasons.EndedBySupporter, (await viewerRun.WaitAsync(Timeout)).EndReason);
        await _stop.CancelAsync();
        await agentRun.WaitAsync(Timeout);
    }

    [Fact]
    public async Task KeyExchange_NotSignedByTheDeviceKey_KeepsTheSessionPlaneClosed()
    {
        var created = (await Sessions.CreateAdHocAsync(_supporterId, null)).Session!;
        var (agent, _, _) = await TestPeer.ConnectAgentAsync(_factory.Server, created.Code);
        await using var agentHandle = agent;

        using var deviceKey = ECDsa.Create(ECCurve.NamedCurves.nistP256);
        var events = new ViewerEvents();
        await using var viewer = Viewer(await LinkAsync(created.SessionId, deviceKey.ExportSubjectPublicKeyInfo()), events);
        var run = viewer.RunAsync(CancellationToken.None);

        var request = (await agent.ExpectEventuallyAsync(Frame.BodyOneofCase.ConsentRequest)).ConsentRequest;
        await agent.SendAsync(new Frame { ConsentResponse = new ConsentResponse { SessionId = request.SessionId, ViewerId = request.ViewerId, Granted = true } });
        var exchange = (await agent.ExpectEventuallyAsync(Frame.BodyOneofCase.KeyExchange)).KeyExchange;

        // A man in the middle answers with its own key, signed by some other key.
        using var agentKey = new E2EKeyPair();
        using var otherKey = ECDsa.Create(ECCurve.NamedCurves.nistP256);
        await agent.SendAsync(KeyExchangeAnswer(exchange.ViewerId, agentKey.PublicKey, otherKey));
        Assert.Equal(ViewerErrors.DeviceSignatureInvalid, await events.FirstError.Task.WaitAsync(Timeout));
        Assert.False(viewer.IsReady);
        Assert.False(await viewer.SendAsync(Chat("secret"), CancellationToken.None));

        // The request is used up: even a correctly signed late answer is ignored.
        await agent.SendAsync(KeyExchangeAnswer(exchange.ViewerId, agentKey.PublicKey, deviceKey));
        await agent.SendAsync(new Frame { EndSession = new EndSession { SessionId = created.SessionId.ToString(), Reason = "done" } });
        Assert.Equal(SessionEndReasons.EndedByCustomer, (await run.WaitAsync(Timeout)).EndReason);
        Assert.Equal(0, events.ReadyCount);
    }

    [Fact]
    public async Task HostileAgentData_WrongChannelOrReplay_IsDropped()
    {
        var created = (await Sessions.CreateAdHocAsync(_supporterId, null)).Session!;
        var (agent, _, _) = await TestPeer.ConnectAgentAsync(_factory.Server, created.Code);
        await using var agentHandle = agent;

        var events = new ViewerEvents();
        await using var viewer = Viewer(await LinkAsync(created.SessionId), events);
        var run = viewer.RunAsync(CancellationToken.None);

        var request = (await agent.ExpectEventuallyAsync(Frame.BodyOneofCase.ConsentRequest)).ConsentRequest;
        await agent.SendAsync(new Frame { ConsentResponse = new ConsentResponse { SessionId = request.SessionId, ViewerId = request.ViewerId, Granted = true } });
        var exchange = (await agent.ExpectEventuallyAsync(Frame.BodyOneofCase.KeyExchange)).KeyExchange;

        var sessionId = created.SessionId.ToString();
        using var agentKey = new E2EKeyPair();
        await agent.SendAsync(new Frame { KeyExchange = new KeyExchange { ViewerId = exchange.ViewerId, EphemeralPublicKey = ByteString.CopyFrom(agentKey.PublicKey) } });
        using var cipher = SessionCrypto.Establish(E2ERole.Agent, agentKey, sessionId, agentKey.PublicKey, exchange.EphemeralPublicKey.ToByteArray());
        await events.Ready.Task.WaitAsync(Timeout);

        // A chat message labelled as video, then a valid one and its replay: only the valid one arrives.
        await agent.SendAsync(Data(sessionId, exchange.ViewerId, cipher, Channel.Video, Chat("relabelled")));
        var valid = Data(sessionId, exchange.ViewerId, cipher, Channel.Chat, Chat("valid"));
        await agent.SendAsync(valid);
        await agent.SendAsync(valid);
        Assert.Equal("valid", (await events.FirstPayload.Task.WaitAsync(Timeout)).ChatMessage.Text);

        await agent.SendAsync(new Frame { EndSession = new EndSession { SessionId = sessionId, Reason = "done" } });
        await run.WaitAsync(Timeout);
        Assert.Single(events.Payloads);
    }

    [Fact]
    public async Task UsedTicket_IsRefused()
    {
        var created = (await Sessions.CreateAdHocAsync(_supporterId, null)).Session!;
        var link = await LinkAsync(created.SessionId);
        var (first, _) = await TestPeer.ConnectViewerAsync(_factory.Server, link.Ticket);
        await using var firstHandle = first;

        var events = new ViewerEvents();
        await using var viewer = Viewer(link, events);
        var result = await viewer.RunAsync(CancellationToken.None).WaitAsync(Timeout);

        Assert.Equal(ErrorCodes.AuthFailed, result.ErrorCode);
        Assert.False(result.Succeeded);
        Assert.Empty(events.Statuses);
        await Assert.ThrowsAsync<InvalidOperationException>(() => viewer.RunAsync(CancellationToken.None));
    }

    private ViewerSession Viewer(ViewerLaunchLink link, ViewerEvents events) =>
        new(link, new TestServerConnector(_factory.Server, "198.51.100.40"), events, "linux");

    private async Task<ViewerLaunchLink> LinkAsync(Guid sessionId, byte[]? deviceKey = null)
    {
        var ticket = await Sessions.IssueTicketAsync(_factory, sessionId, _supporterId, userIsAdmin: false);
        return ViewerLaunchLink.Create(PublicServer, sessionId, Assert.IsType<string>(ticket), deviceKey);
    }

    private static SessionPayload Chat(string text) => new() { ChatMessage = new ChatMessage { Author = "Sam", Text = text } };

    private static Frame KeyExchangeAnswer(string viewerId, byte[] ephemeralKey, ECDsa signer) => new()
    {
        KeyExchange = new KeyExchange
        {
            ViewerId = viewerId,
            EphemeralPublicKey = ByteString.CopyFrom(ephemeralKey),
            DeviceSignature = ByteString.CopyFrom(signer.SignData(ephemeralKey, HashAlgorithmName.SHA256, DSASignatureFormat.IeeeP1363FixedFieldConcatenation)),
        },
    };

    private static Frame Data(string sessionId, string viewerId, SessionCipher cipher, Channel channel, SessionPayload payload)
    {
        var (sequence, ciphertext) = cipher.Encrypt((uint)channel, payload.ToByteArray());
        return new Frame
        {
            SessionData = new SessionData { SessionId = sessionId, ViewerId = viewerId, Channel = (uint)channel, Sequence = sequence, Ciphertext = ByteString.CopyFrom(ciphertext) },
        };
    }

    private AgentSessionOptions AgentOptions(string code) => new()
    {
        ServerUri = _factory.Server.BaseAddress,
        Code = code,
        Machine = new MachineInfo { MachineName = "CUSTOMER-PC", OsName = "Windows", OsVersion = "11" },
        Platform = "windows",
    };

    private DeviceAgentOptions DeviceOptions(string token) => new()
    {
        ServerUri = _factory.Server.BaseAddress,
        EnrollmentToken = token,
        Machine = new MachineInfo { MachineName = "SERVER-01", OsName = "Windows Server", OsVersion = "2025" },
        Platform = "windows",
        MinReconnectDelay = TimeSpan.FromMilliseconds(100),
    };

    /// <summary>Records what the viewer core reports.</summary>
    private sealed class ViewerEvents : IViewerSessionEvents
    {
        private int _readyCount;

        public ConcurrentQueue<WireStatus> Statuses { get; } = new();

        public ConcurrentQueue<string> Errors { get; } = new();

        public ConcurrentQueue<SessionPayload> Payloads { get; } = new();

        public TaskCompletionSource<string> Ready { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);

        public TaskCompletionSource<string> FirstError { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);

        public TaskCompletionSource<SessionPayload> FirstPayload { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);

        public int ReadyCount => Volatile.Read(ref _readyCount);

        public int Reconnects { get; private set; }

        public async Task WaitForReadyAsync(int count)
        {
            var deadline = DateTime.UtcNow + NativeViewerEndToEndTests.Timeout;
            while (ReadyCount < count)
            {
                Assert.True(DateTime.UtcNow < deadline, $"ready {ReadyCount} times instead of {count}");
                await Task.Delay(50);
            }
        }

        public void OnReconnecting() => Reconnects++;

        public ConcurrentQueue<ParticipantsView> Participants { get; } = new();

        public void OnParticipantsChanged(ParticipantsView participants) => Participants.Enqueue(participants);

        public async Task<ChatMessage> WaitForSupporterChatAsync()
        {
            var deadline = DateTime.UtcNow + NativeViewerEndToEndTests.Timeout;
            while (true)
            {
                if (Payloads.FirstOrDefault(p => p.ChatMessage?.FromSupporter == true) is { } found)
                {
                    return found.ChatMessage;
                }

                Assert.True(DateTime.UtcNow < deadline, "no message of the other supporter");
                await Task.Delay(50);
            }
        }

        public async Task WaitForControlAsync(bool hasControl)
        {
            var deadline = DateTime.UtcNow + NativeViewerEndToEndTests.Timeout;
            while (Participants.LastOrDefault()?.HasControl != hasControl)
            {
                Assert.True(DateTime.UtcNow < deadline, $"control is not {hasControl}");
                await Task.Delay(50);
            }
        }

        public void OnStatusChanged(WireStatus status, string? endReason) => Statuses.Enqueue(status);

        public void OnReady(string securityCode)
        {
            Interlocked.Increment(ref _readyCount);
            Ready.TrySetResult(securityCode);
        }

        public void OnPayload(SessionPayload payload)
        {
            Payloads.Enqueue(payload);
            FirstPayload.TrySetResult(payload);
        }

        public void OnError(string code)
        {
            Errors.Enqueue(code);
            FirstError.TrySetResult(code);
        }
    }
}
