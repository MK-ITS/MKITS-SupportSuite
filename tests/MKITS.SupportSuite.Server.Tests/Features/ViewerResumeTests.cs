// SPDX-License-Identifier: AGPL-3.0-only
// Copyright (C) MK-ITSolutions and contributors

using Google.Protobuf;
using Microsoft.AspNetCore.Identity;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using MKITS.SupportSuite.Common.Protocol;
using MKITS.SupportSuite.Common.Protocol.V0;
using MKITS.SupportSuite.Server.Features.Identity;
using MKITS.SupportSuite.Server.Features.Relay;
using MKITS.SupportSuite.Server.Features.Sessions;
using MKITS.SupportSuite.Server.Infrastructure.Data;
using MKITS.SupportSuite.Server.Tests.TestSupport;
using WireStatus = MKITS.SupportSuite.Common.Protocol.V0.SessionStatus;

namespace MKITS.SupportSuite.Server.Tests.Features;

/// <summary>A supporter (and an ad-hoc client) coming back after a lost connection.</summary>
public sealed class ViewerResumeTests : IAsyncLifetime, IDisposable
{
    private readonly ManualTimeProvider _time = new(DateTimeOffset.UtcNow);
    private MkitsWebApplicationFactory _factory = default!;
    private Guid _supporterId;
    private Guid _sessionId;

    private SessionService Sessions => _factory.Services.GetRequiredService<SessionService>();

    private SessionHub Hub => _factory.Services.GetRequiredService<SessionHub>();

    public async Task InitializeAsync()
    {
        _factory = new MkitsWebApplicationFactory { ConfigureServices = services => services.AddSingleton<TimeProvider>(_time) };
        _ = _factory.Server; // start the host

        await using var scope = _factory.Services.CreateAsyncScope();
        var users = scope.ServiceProvider.GetRequiredService<UserManager<MkitsUser>>();
        var supporter = new MkitsUser { Id = Guid.NewGuid(), UserName = "supporter", Email = "supporter@example.test", DisplayName = "Sam Supporter" };
        Assert.True((await users.CreateAsync(supporter, "a long test passphrase")).Succeeded);
        Assert.True((await users.AddToRoleAsync(supporter, Roles.User)).Succeeded);
        _supporterId = supporter.Id;
    }

    public Task DisposeAsync() => Task.CompletedTask;

    public void Dispose() => _factory?.Dispose();

    [Fact]
    public async Task BeforeTheServerNoticedTheLoss_ReplacesTheOldConnection_WithConsentAndControl()
    {
        var (agent, old, oldAuth) = await StartAsync(PeerCapabilities.ViewerResume);
        await using var agentHandle = agent;
        await using var oldHandle = old;

        var (viewer, auth) = await ResumeAsync("/ws/viewer", PeerRole.Viewer, oldAuth.ResumeToken);
        await using var viewerHandle = viewer;

        Assert.NotEqual(oldAuth.PeerId, auth.PeerId);
        Assert.NotEqual(oldAuth.ResumeToken, auth.ResumeToken);
        Assert.Equal(oldAuth.PeerId, (await agent.ExpectEventuallyAsync(Frame.BodyOneofCase.ViewerLeft)).ViewerLeft.ViewerId);
        var joined = (await agent.ExpectAsync(Frame.BodyOneofCase.ViewerJoined)).ViewerJoined;
        Assert.Equal(auth.PeerId, joined.ViewerId);
        Assert.Equal([oldAuth.PeerId], joined.PreviousViewerIds);
        await viewer.ExpectEventuallyAsync(Frame.BodyOneofCase.SessionState, f => f.SessionState.Status == WireStatus.Active);

        // The next thing the agent hears is the input – no question, and the dead connection no longer holds the mouse.
        await viewer.SendAsync(Input());
        var input = (await agent.ExpectAsync(Frame.BodyOneofCase.SessionData)).SessionData;
        Assert.Equal(auth.PeerId, input.ViewerId);
        Assert.Null(await ReadToTheEndAsync(old));
    }

    [Fact]
    public async Task AfterTheLoss_TheSessionGoesOn_WithoutAnotherQuestion()
    {
        var (agent, old, oldAuth) = await StartAsync(PeerCapabilities.ViewerResume);
        await using var agentHandle = agent;
        await LoseAsync(old, agent);

        var (viewer, _) = await ResumeAsync("/ws/viewer", PeerRole.Viewer, oldAuth.ResumeToken);
        await using var viewerHandle = viewer;

        await viewer.ExpectEventuallyAsync(Frame.BodyOneofCase.SessionState, f => f.SessionState.Status == WireStatus.Active);
        Assert.Equal([oldAuth.PeerId], (await agent.ExpectEventuallyAsync(Frame.BodyOneofCase.ViewerJoined)).ViewerJoined.PreviousViewerIds);
        await viewer.SendAsync(Input());
        await agent.ExpectEventuallyAsync(Frame.BodyOneofCase.SessionData);
    }

    [Fact]
    public async Task ColleagueInTheSession_HasControlOnlyInTheMeantime()
    {
        var (agent, old, oldAuth) = await StartAsync(PeerCapabilities.ViewerResume);
        await using var agentHandle = agent;
        var (colleague, colleagueAuth) = await TestPeer.ConnectViewerAsync(_factory.Server, await TicketAsync());
        await using var colleagueHandle = colleague;
        var request = (await agent.ExpectEventuallyAsync(Frame.BodyOneofCase.ConsentRequest)).ConsentRequest;
        await agent.SendAsync(new Frame { ConsentResponse = new ConsentResponse { SessionId = request.SessionId, ViewerId = request.ViewerId, Granted = true } });
        await colleague.ExpectEventuallyAsync(Frame.BodyOneofCase.SessionState, f => f.SessionState.Status == WireStatus.Active);

        // The newest window of the same supporter has it by itself. (Asking for it here as well could overtake what follows.)
        await old.ExpectEventuallyAsync(Frame.BodyOneofCase.SessionParticipants, f => f.SessionParticipants.ControllerViewerId == colleagueAuth.PeerId);
        await old.SendAsync(new Frame { TakeControl = new TakeControl { SessionId = _sessionId.ToString() } });
        await old.ExpectEventuallyAsync(Frame.BodyOneofCase.SessionParticipants, f => f.SessionParticipants.ControllerViewerId == oldAuth.PeerId);

        old.Abort();
        await old.DisposeAsync();
        await agent.ExpectEventuallyAsync(Frame.BodyOneofCase.ViewerLeft);
        await colleague.SendAsync(Input());
        Assert.Equal(colleagueAuth.PeerId, (await agent.ExpectEventuallyAsync(Frame.BodyOneofCase.SessionData)).SessionData.ViewerId);

        var (viewer, auth) = await ResumeAsync("/ws/viewer", PeerRole.Viewer, oldAuth.ResumeToken);
        await using var viewerHandle = viewer;
        await colleague.SendAsync(Input()); // no longer
        await colleague.SendAsync(new Frame { Ping = new Ping { TimestampMs = 1 } });
        await colleague.ExpectEventuallyAsync(Frame.BodyOneofCase.Pong); // the input before it was handled
        await viewer.SendAsync(Input());
        Assert.Equal(auth.PeerId, (await agent.ExpectEventuallyAsync(Frame.BodyOneofCase.SessionData)).SessionData.ViewerId);
    }

    [Fact]
    public async Task WhileTheAgentIsAwayToo_ItLearnsEveryEarlierId()
    {
        var (agent, old, oldAuth) = await StartAsync(PeerCapabilities.ViewerResume);
        agent.Abort();
        await agent.DisposeAsync();
        await old.ExpectEventuallyAsync(Frame.BodyOneofCase.SessionState, f => f.SessionState.Status == WireStatus.Suspended);

        var (second, secondAuth) = await ResumeAsync("/ws/viewer", PeerRole.Viewer, oldAuth.ResumeToken);
        var (third, thirdAuth) = await ResumeAsync("/ws/viewer", PeerRole.Viewer, secondAuth.ResumeToken);
        await using var oldHandle = old;
        await using var secondHandle = second;
        await using var thirdHandle = third;

        var (back, _) = await ResumeAsync("/ws/agent", PeerRole.Agent, _agentToken, PeerCapabilities.ViewerResume);
        await using var backHandle = back;
        var joined = (await back.ExpectEventuallyAsync(Frame.BodyOneofCase.ViewerJoined)).ViewerJoined;
        Assert.Equal(thirdAuth.PeerId, joined.ViewerId);
        Assert.Equal([oldAuth.PeerId, secondAuth.PeerId], joined.PreviousViewerIds);
        await third.ExpectEventuallyAsync(Frame.BodyOneofCase.SessionState, f => f.SessionState.Status == WireStatus.Active);
    }

    [Fact]
    public async Task AgentIsBackWithAnOlderVersion_AsksAgain()
    {
        var (agent, old, oldAuth) = await StartAsync(PeerCapabilities.ViewerResume);
        await using var oldHandle = old;
        agent.Abort();
        await agent.DisposeAsync();
        await old.ExpectEventuallyAsync(Frame.BodyOneofCase.SessionState, f => f.SessionState.Status == WireStatus.Suspended);
        var (viewer, auth) = await ResumeAsync("/ws/viewer", PeerRole.Viewer, oldAuth.ResumeToken);
        await using var viewerHandle = viewer;

        var (back, _) = await ResumeAsync("/ws/agent", PeerRole.Agent, _agentToken);
        await using var backHandle = back;

        Assert.Equal(auth.PeerId, (await back.ExpectEventuallyAsync(Frame.BodyOneofCase.ConsentRequest)).ConsentRequest.ViewerId);
    }

    [Fact]
    public async Task AgentThatDoesNotKeepTheConsent_AsksAgain()
    {
        var (agent, old, oldAuth) = await StartAsync();
        await using var agentHandle = agent;
        await LoseAsync(old, agent);

        var (viewer, auth) = await ResumeAsync("/ws/viewer", PeerRole.Viewer, oldAuth.ResumeToken);
        await using var viewerHandle = viewer;

        Assert.Equal(auth.PeerId, (await agent.ExpectEventuallyAsync(Frame.BodyOneofCase.ConsentRequest)).ConsentRequest.ViewerId);
    }

    [Theory]
    [InlineData(PeerRole.Viewer)]
    [InlineData(PeerRole.Agent)]
    public async Task AnswerGotLost_TheTokenWorksAgain_UntilTheNewOneArrived(PeerRole role)
    {
        var (agent, viewer, viewerAuth) = await StartAsync(PeerCapabilities.ViewerResume);
        await using var agentHandle = agent;
        await using var viewerHandle = viewer;
        var token = role == PeerRole.Agent ? _agentToken : viewerAuth.ResumeToken;
        var path = role == PeerRole.Agent ? "/ws/agent" : "/ws/viewer";

        var (first, _) = await ResumeAsync(path, role, token, PeerCapabilities.ViewerResume);
        first.Abort(); // on a bad line: this peer never saw the new token
        await first.DisposeAsync();
        var (second, _) = await ResumeAsync(path, role, token, PeerCapabilities.ViewerResume);
        await using var secondHandle = second;

        await second.SendAsync(new Frame { Ping = new Ping { TimestampMs = 1 } });
        await second.ExpectEventuallyAsync(Frame.BodyOneofCase.Pong); // it is there: the old token is worthless now

        await ExpectRefusedAsync(path, role, token);
    }

    [Fact]
    public async Task TooLate_OrWrongToken_IsRefused()
    {
        var (agent, old, oldAuth) = await StartAsync(PeerCapabilities.ViewerResume);
        await using var agentHandle = agent;
        await ExpectRefusedAsync("/ws/viewer", PeerRole.Viewer, "wrong");
        await ExpectRefusedAsync("/ws/viewer", PeerRole.Viewer, _agentToken);
        await LoseAsync(old, agent);

        _time.Advance(new SessionOptions().SuspendGracePeriod + TimeSpan.FromSeconds(1));

        // Any number of times: the token was genuine, so it does not count for the IP bans.
        for (var i = 0; i < 6; i++)
        {
            await ExpectRefusedAsync("/ws/viewer", PeerRole.Viewer, oldAuth.ResumeToken);
        }
    }

    [Fact]
    public async Task DisabledUser_CannotComeBack()
    {
        var (agent, old, oldAuth) = await StartAsync(PeerCapabilities.ViewerResume);
        await using var agentHandle = agent;
        await LoseAsync(old, agent);
        await using (var db = await _factory.Services.GetRequiredService<IDbContextFactory<MkitsDbContext>>().CreateDbContextAsync())
        {
            await db.Database.ExecuteSqlRawAsync("UPDATE AspNetUsers SET IsDisabled = 1");
        }

        await ExpectRefusedAsync("/ws/viewer", PeerRole.Viewer, oldAuth.ResumeToken);
    }

    [Fact]
    public async Task RenamedMeanwhile_ComesBack_UnderTheNameTheCustomerAgreedTo()
    {
        var (agent, old, oldAuth) = await StartAsync(PeerCapabilities.ViewerResume);
        await using var agentHandle = agent;
        await LoseAsync(old, agent);
        await ChangeUserAsync("UPDATE AspNetUsers SET DisplayName = 'Sam Married'");

        var (viewer, _) = await ResumeAsync("/ws/viewer", PeerRole.Viewer, oldAuth.ResumeToken);
        await using var viewerHandle = viewer;

        await viewer.ExpectEventuallyAsync(Frame.BodyOneofCase.SessionState, f => f.SessionState.Status == WireStatus.Active); // no question
        Assert.Equal("Sam Supporter", (await agent.ExpectEventuallyAsync(Frame.BodyOneofCase.ViewerJoined)).ViewerJoined.DisplayName);
    }

    [Fact]
    public async Task PasswordChangedMeanwhile_CannotComeBack()
    {
        var (agent, old, oldAuth) = await StartAsync(PeerCapabilities.ViewerResume);
        await using var agentHandle = agent;
        await LoseAsync(old, agent);
        await ChangeUserAsync("UPDATE AspNetUsers SET SecurityStamp = 'NEW'");

        await ExpectRefusedAsync("/ws/viewer", PeerRole.Viewer, oldAuth.ResumeToken);
    }

    [Fact]
    public async Task PasswordChangedOutsideThisProcess_EndsTheConnectionWithinAMinute()
    {
        var (agent, viewer, _) = await StartAsync(PeerCapabilities.ViewerResume);
        await using var agentHandle = agent;
        await using var viewerHandle = viewer;
        await ChangeUserAsync("UPDATE AspNetUsers SET SecurityStamp = 'NEW'"); // as "recover-admin" does

        _time.Advance(SessionHub.ViewerCheckInterval);
        await Hub.TickAsync(CancellationToken.None);

        await viewer.ExpectErrorAndCloseAsync(ErrorCodes.LoginEnded);
        await agent.ExpectEventuallyAsync(Frame.BodyOneofCase.ViewerLeft);
    }

    private async Task ChangeUserAsync(string sql)
    {
        await using var db = await _factory.Services.GetRequiredService<IDbContextFactory<MkitsDbContext>>().CreateDbContextAsync();
        await db.Database.ExecuteSqlRawAsync(sql);
    }

    [Fact]
    public async Task SupporterWaitingForTheCustomer_ComesBack_AndMeetsTheAgent()
    {
        var created = (await Sessions.CreateAdHocAsync(_supporterId, null)).Session!;
        _sessionId = created.SessionId;
        var (old, oldAuth) = await TestPeer.ConnectViewerAsync(_factory.Server, await TicketAsync());
        old.Abort();
        await old.DisposeAsync();

        var (viewer, auth) = await ResumeAsync("/ws/viewer", PeerRole.Viewer, oldAuth.ResumeToken);
        await using var viewerHandle = viewer;
        var (agent, _, _) = await TestPeer.ConnectAgentAsync(_factory.Server, created.Code);
        await using var agentHandle = agent;
        Assert.Equal(auth.PeerId, (await agent.ExpectEventuallyAsync(Frame.BodyOneofCase.ConsentRequest)).ConsentRequest.ViewerId);
    }

    [Fact]
    public async Task SupporterWhoDoesNotComeBack_LeavesNothingBehind()
    {
        var created = (await Sessions.CreateAdHocAsync(_supporterId, null)).Session!;
        _sessionId = created.SessionId;
        var (viewer, _) = await TestPeer.ConnectViewerAsync(_factory.Server, await TicketAsync());
        viewer.Abort();
        await viewer.DisposeAsync();

        _time.Advance(TimeSpan.FromMinutes(4));
        for (var i = 0; i < 100 && Hub.LiveSessionCount > 0; i++)
        {
            await Hub.TickAsync(CancellationToken.None);
            await Task.Delay(50);
            _time.Advance(TimeSpan.FromMinutes(4));
        }

        Assert.Equal(0, Hub.LiveSessionCount);
    }

    private string _agentToken = string.Empty;

    private async Task<(TestPeer Agent, TestPeer Viewer, AuthResult ViewerAuth)> StartAsync(params string[] capabilities)
    {
        var created = (await Sessions.CreateAdHocAsync(_supporterId, null)).Session!;
        _sessionId = created.SessionId;
        var (agent, agentAuth, _) = await TestPeer.ConnectAgentAsync(_factory.Server, created.Code, capabilities);
        _agentToken = agentAuth.ResumeToken;
        var (viewer, viewerAuth) = await TestPeer.ConnectViewerAsync(_factory.Server, await TicketAsync());
        var request = (await agent.ExpectEventuallyAsync(Frame.BodyOneofCase.ConsentRequest)).ConsentRequest;
        await agent.SendAsync(new Frame { ConsentResponse = new ConsentResponse { SessionId = request.SessionId, ViewerId = request.ViewerId, Granted = true } });
        await viewer.ExpectEventuallyAsync(Frame.BodyOneofCase.SessionState, f => f.SessionState.Status == WireStatus.Active);
        await agent.ExpectEventuallyAsync(Frame.BodyOneofCase.SessionState, f => f.SessionState.Status == WireStatus.Active);
        return (agent, viewer, viewerAuth);
    }

    private static async Task LoseAsync(TestPeer viewer, TestPeer agent)
    {
        viewer.Abort();
        await viewer.DisposeAsync();
        await agent.ExpectEventuallyAsync(Frame.BodyOneofCase.SessionState, f => f.SessionState.Status == WireStatus.WaitingForViewer);
    }

    private async Task<(TestPeer Peer, AuthResult Auth)> ResumeAsync(string path, PeerRole role, string token, params string[] capabilities)
    {
        var peer = await SendResumeAsync(path, role, token, capabilities);
        return (peer, (await peer.ExpectAsync(Frame.BodyOneofCase.AuthResult)).AuthResult);
    }

    private async Task ExpectRefusedAsync(string path, PeerRole role, string token)
    {
        await using var peer = await SendResumeAsync(path, role, token, []);
        await peer.ExpectErrorAndCloseAsync(ErrorCodes.AuthFailed);
    }

    private async Task<TestPeer> SendResumeAsync(string path, PeerRole role, string token, string[] capabilities)
    {
        var peer = await TestPeer.ConnectAsync(_factory.Server, path);
        await peer.HelloAsync(role, capabilities: capabilities);
        await peer.SendAsync(new Frame { Authenticate = new Authenticate { Resume = new Resume { SessionId = _sessionId.ToString(), Token = token } } });
        return peer;
    }

    private async Task<string> TicketAsync() =>
        Assert.IsType<string>(await Sessions.IssueTicketAsync(_factory, _sessionId, _supporterId, userIsAdmin: false));

    private static async Task<Frame?> ReadToTheEndAsync(TestPeer peer)
    {
        Frame? frame;
        do
        {
            frame = await peer.ReceiveAsync();
        }
        while (frame is not null);

        return frame;
    }

    private Frame Input() => new()
    {
        SessionData = new SessionData
        {
            SessionId = _sessionId.ToString(),
            Channel = (uint)Channel.Input,
            Sequence = 1,
            Ciphertext = ByteString.CopyFrom(new byte[64]),
        },
    };
}
