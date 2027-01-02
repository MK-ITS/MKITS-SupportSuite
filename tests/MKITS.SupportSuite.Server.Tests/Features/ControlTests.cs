// SPDX-License-Identifier: AGPL-3.0-only
// Copyright (C) MK-ITSolutions and contributors

using Google.Protobuf;
using Microsoft.AspNetCore.Identity;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using MKITS.SupportSuite.Common.Protocol.V0;
using MKITS.SupportSuite.Server.Features.Audit;
using MKITS.SupportSuite.Server.Features.Devices;
using MKITS.SupportSuite.Server.Features.Identity;
using MKITS.SupportSuite.Server.Features.Sessions;
using MKITS.SupportSuite.Server.Infrastructure.Data;
using MKITS.SupportSuite.Server.Tests.TestSupport;
using WireStatus = MKITS.SupportSuite.Common.Protocol.V0.SessionStatus;

namespace MKITS.SupportSuite.Server.Tests.Features;

/// <summary>Several supporters in one session: who has mouse and keyboard, and what everybody is told.</summary>
public sealed class ControlTests : IAsyncLifetime, IDisposable
{
    private MkitsWebApplicationFactory _factory = default!;
    private Guid _samId;
    private Guid _adaId;
    private Guid _sessionId;
    private TestPeer _agent = default!;

    private SessionService Sessions => _factory.Services.GetRequiredService<SessionService>();

    public async Task InitializeAsync()
    {
        _factory = new MkitsWebApplicationFactory();
        _ = _factory.Server; // start the host
        _samId = await AddUserAsync("sam", "Sam Supporter", Roles.User);
        _adaId = await AddUserAsync("ada", "Ada Admin", Roles.Admin);

        var created = (await Sessions.CreateAdHocAsync(_samId, null)).Session!;
        _sessionId = created.SessionId;
        (_agent, _, _) = await TestPeer.ConnectAgentAsync(_factory.Server, created.Code);
    }

    public async Task DisposeAsync() => await _agent.DisposeAsync();

    public void Dispose() => _factory?.Dispose();

    [Fact]
    public async Task TakeControl_MovesMouseAndKeyboard_AndEverybodyIsTold()
    {
        var (sam, samId) = await JoinAsync(_samId);
        await using var samHandle = sam;
        Assert.Equal(samId, (await ParticipantsAsync(sam, 1)).ControllerViewerId);
        var (ada, adaId) = await JoinAsync(_adaId);
        await using var adaHandle = ada;

        var list = await ParticipantsAsync(ada, 2);
        Assert.Equal(samId, list.ControllerViewerId);
        Assert.Equal([("Ada Admin", true), ("Sam Supporter", false)], list.Participants.Select(p => (p.DisplayName, p.SameUser)).Order());
        Assert.Contains("control", list.Participants[0].Permissions);
        Assert.Equal(samId, (await ParticipantsAsync(sam, 2)).ControllerViewerId);

        await ada.SendAsync(new Frame { TakeControl = new TakeControl { SessionId = _sessionId.ToString() } });

        Assert.Equal(adaId, (await ParticipantsAsync(ada, 2)).ControllerViewerId);
        Assert.Equal(adaId, (await ParticipantsAsync(sam, 2)).ControllerViewerId);
        await InputFromAsync(sam);
        await InputFromAsync(ada);
        Assert.Equal(adaId, (await _agent.ExpectEventuallyAsync(Frame.BodyOneofCase.SessionData)).SessionData.ViewerId); // Sam's was dropped

        await using var db = await _factory.Services.GetRequiredService<IDbContextFactory<MkitsDbContext>>().CreateDbContextAsync();
        Assert.Equal(_adaId.ToString(), (await db.AuditEvents.SingleAsync(a => a.EventType == AuditEventTypes.SessionControlTaken)).ActorId);
    }

    [Fact]
    public async Task ControllerLeaves_TheOtherOneHasControl_AndIsTold()
    {
        var (sam, _) = await JoinAsync(_samId);
        var (ada, adaId) = await JoinAsync(_adaId);
        await using var adaHandle = ada;
        await ParticipantsAsync(ada, 2);

        await sam.DisposeAsync();

        Assert.Equal(adaId, (await ParticipantsAsync(ada, 1)).ControllerViewerId);
    }

    [Fact]
    public async Task TakeControl_WithoutThePermission_ChangesNothing()
    {
        var (sam, samId) = await JoinAsync(_samId);
        await using var samHandle = sam;
        var (ada, _) = await JoinAsync(_adaId, DevicePermissions.View);
        await using var adaHandle = ada;
        Assert.Equal(samId, (await ParticipantsAsync(ada, 2)).ControllerViewerId);

        await ada.SendAsync(new Frame { TakeControl = new TakeControl { SessionId = _sessionId.ToString() } });
        await InputFromAsync(ada); // returns once the server handled both
        await InputFromAsync(sam);

        Assert.Equal(samId, (await _agent.ExpectEventuallyAsync(Frame.BodyOneofCase.SessionData)).SessionData.ViewerId);
    }

    [Fact]
    public async Task SameSupporterOpensAnotherWindow_ItHasControl()
    {
        var (first, firstId) = await JoinAsync(_samId);
        await using var firstHandle = first;
        Assert.Equal(firstId, (await ParticipantsAsync(first, 1)).ControllerViewerId);

        var (second, secondId) = await JoinAsync(_samId);
        await using var secondHandle = second;

        var list = await ParticipantsAsync(first, 2);
        Assert.Equal(secondId, list.ControllerViewerId);
        Assert.All(list.Participants, p => Assert.True(p.SameUser));
    }

    [Fact]
    public async Task RunningSession_NewSupporterWaitsForTheCustomer_AndLearnsNothingBefore()
    {
        var (sam, _) = await JoinAsync(_samId);
        await using var samHandle = sam;

        var (ada, _) = await TestPeer.ConnectViewerAsync(_factory.Server, Ticket(_adaId, DevicePermissions.All));
        await using var adaHandle = ada;
        var request = (await _agent.ExpectEventuallyAsync(Frame.BodyOneofCase.ConsentRequest)).ConsentRequest;
        Assert.Equal(WireStatus.AwaitingConsent, (await ada.ExpectAsync(Frame.BodyOneofCase.SessionState)).SessionState.Status); // not "connected"
        await _agent.SendAsync(Answer(request));

        Assert.Equal(WireStatus.Active, (await ada.ExpectAsync(Frame.BodyOneofCase.SessionState)).SessionState.Status);
        await ParticipantsAsync(ada, 2);
    }

    private async Task<(TestPeer Viewer, string Id)> JoinAsync(Guid userId, DevicePermissions permissions = DevicePermissions.All)
    {
        var (viewer, auth) = await TestPeer.ConnectViewerAsync(_factory.Server, Ticket(userId, permissions));
        var request = (await _agent.ExpectEventuallyAsync(Frame.BodyOneofCase.ConsentRequest)).ConsentRequest;
        await _agent.SendAsync(Answer(request));
        await viewer.ExpectEventuallyAsync(Frame.BodyOneofCase.SessionState, f => f.SessionState.Status == WireStatus.Active);
        return (viewer, auth.PeerId);
    }

    private string Ticket(Guid userId, DevicePermissions permissions)
    {
        using var db = _factory.Services.GetRequiredService<IDbContextFactory<MkitsDbContext>>().CreateDbContext();
        var login = new LoginReference(db.Users.Where(u => u.Id == userId).Select(u => u.SecurityStamp).Single()!, "test-login");
        return _factory.Services.GetRequiredService<ViewerTicketStore>().Issue(_sessionId, userId, TimeSpan.FromMinutes(1), permissions, login);
    }

    private static Frame Answer(ConsentRequest request) =>
        new() { ConsentResponse = new ConsentResponse { SessionId = request.SessionId, ViewerId = request.ViewerId, Granted = true } };

    /// <summary>The next list with so many people in it.</summary>
    private static async Task<SessionParticipants> ParticipantsAsync(TestPeer viewer, int count) =>
        (await viewer.ExpectEventuallyAsync(Frame.BodyOneofCase.SessionParticipants, f => f.SessionParticipants.Participants.Count == count)).SessionParticipants;

    private async Task InputFromAsync(TestPeer viewer)
    {
        await viewer.SendAsync(new Frame
        {
            SessionData = new SessionData { SessionId = _sessionId.ToString(), Channel = (uint)Channel.Input, Sequence = 1, Ciphertext = ByteString.CopyFrom(new byte[64]) },
        });
        await viewer.SendAsync(new Frame { Ping = new Ping { TimestampMs = 1 } });
        await viewer.ExpectEventuallyAsync(Frame.BodyOneofCase.Pong); // the input before it was handled
    }

    private async Task<Guid> AddUserAsync(string name, string displayName, string role)
    {
        await using var scope = _factory.Services.CreateAsyncScope();
        var users = scope.ServiceProvider.GetRequiredService<UserManager<MkitsUser>>();
        var user = new MkitsUser { Id = Guid.NewGuid(), UserName = name, Email = name + "@example.test", DisplayName = displayName };
        Assert.True((await users.CreateAsync(user, "a long test passphrase")).Succeeded);
        Assert.True((await users.AddToRoleAsync(user, role)).Succeeded);
        return user.Id;
    }
}
