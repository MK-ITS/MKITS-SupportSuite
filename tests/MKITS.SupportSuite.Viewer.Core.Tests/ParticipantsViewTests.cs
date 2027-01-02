// SPDX-License-Identifier: AGPL-3.0-only
// Copyright (C) MK-ITSolutions and contributors

using MKITS.SupportSuite.Common.Protocol.V0;
using MKITS.SupportSuite.Viewer.Core.Sessions;

namespace MKITS.SupportSuite.Viewer.Core.Tests;

/// <summary>The same cases as participants.test.ts in the browser viewer.</summary>
public sealed class ParticipantsViewTests
{
    [Fact]
    public void From_ControlMovesToAColleague_SaysSoOnce()
    {
        var alone = ParticipantsView.From(Message("v1", Viewer("v1", "Sam", true)), "v1", null);
        Assert.True(alone is { HasControl: true, CanTakeControl: false, Controller: null, Others.Count: 0, TakenOverBy: null });

        var taken = ParticipantsView.From(Message("v2", Viewer("v1", "Sam", true), Viewer("v2", "Ada", false)), "v1", alone);
        var ada = new OtherViewer("Ada", SameUser: false);
        Assert.NotNull(taken);
        Assert.True(taken is { HasControl: false, CanTakeControl: true });
        Assert.Equal(ada, taken.Controller);
        Assert.Equal([ada], taken.Others);
        Assert.Equal(ada, taken.TakenOverBy);

        var third = ParticipantsView.From(Message("v2", Viewer("v1", "Sam", true), Viewer("v2", "Ada", false), Viewer("v3", "Sam", true)), "v1", taken);
        Assert.Null(third?.TakenOverBy);
        Assert.Contains(new OtherViewer("Sam", SameUser: true), third!.Others);
    }

    [Fact]
    public void From_ViewOnly_CannotTakeControl()
    {
        var message = Message(string.Empty, new Participant { ViewerId = "v1", DisplayName = "Sam", Permissions = { "view" }, SameUser = true });

        Assert.True(ParticipantsView.From(message, "v1", null) is { HasControl: false, CanTakeControl: false, Controller: null });
        Assert.Null(ParticipantsView.From(message, "v9", null)); // not about this viewer
    }

    private static SessionParticipants Message(string controller, params Participant[] participants) =>
        new() { SessionId = "s", ControllerViewerId = controller, Participants = { participants } };

    private static Participant Viewer(string id, string name, bool sameUser) =>
        new() { ViewerId = id, DisplayName = name, Permissions = { "view", "control" }, SameUser = sameUser };
}
