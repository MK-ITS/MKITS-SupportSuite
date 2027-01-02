// SPDX-License-Identifier: AGPL-3.0-only
// Copyright (C) MK-ITSolutions and contributors

using MKITS.SupportSuite.Common.Protocol;
using MKITS.SupportSuite.Common.Protocol.V0;

namespace MKITS.SupportSuite.Viewer.Core.Sessions;

/// <summary>Another supporter's viewer in the session; <c>SameUser</c>: another window of this supporter.</summary>
public sealed record OtherViewer(string Name, bool SameUser);

/// <summary>
/// Who is in the session and who has mouse and keyboard, as seen by this viewer (<c>SessionParticipants</c>). Only one
/// viewer at a time has them: what the others click and type is dropped by the relay.
/// </summary>
/// <param name="Permissions">What this viewer may do.</param>
/// <param name="HasControl">This viewer has mouse and keyboard.</param>
/// <param name="Controller">Who has them, if not this viewer; <c>null</c> if nobody does.</param>
/// <param name="Others">Everybody else in the session.</param>
/// <param name="TakenOverBy">Set when this viewer just lost mouse and keyboard to somebody.</param>
public sealed record ParticipantsView(
    ViewerPermissions Permissions, bool HasControl, OtherViewer? Controller, IReadOnlyList<OtherViewer> Others, OtherViewer? TakenOverBy)
{
    /// <summary>"Take over mouse and keyboard" makes sense.</summary>
    public bool CanTakeControl => !HasControl && Permissions.HasFlag(ViewerPermissions.Control);

    /// <summary>What <paramref name="message"/> says to the viewer <paramref name="ownId"/>; <c>null</c> if it is not in it.</summary>
    public static ParticipantsView? From(SessionParticipants message, string ownId, ParticipantsView? before)
    {
        ArgumentNullException.ThrowIfNull(message);
        if (message.Participants.FirstOrDefault(p => p.ViewerId == ownId) is not { } own)
        {
            return null;
        }

        var controller = message.Participants.FirstOrDefault(p => p.ViewerId == message.ControllerViewerId && p != own) is { } other ? Describe(other) : null;
        return new ParticipantsView(
            ChannelPermissions.Parse(own.Permissions),
            message.ControllerViewerId == ownId,
            controller,
            [.. message.Participants.Where(p => p.ViewerId != ownId).Select(Describe)],
            before is { HasControl: true } ? controller : null);
    }

    private static OtherViewer Describe(Participant participant) => new(participant.DisplayName, participant.SameUser);
}
