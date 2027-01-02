// SPDX-License-Identifier: AGPL-3.0-only
// Copyright (C) MK-ITSolutions and contributors

using MKITS.SupportSuite.Common.Protocol.V0;

namespace MKITS.SupportSuite.Viewer.Core.Sessions;

/// <summary>
/// What the viewer UI learns from a <see cref="ViewerSession"/>. Called on the session's receive loop, one call at a
/// time and in order: implementations marshal to their UI thread and must not block.
/// </summary>
public interface IViewerSessionEvents
{
    /// <summary>The session state changed (waiting for the agent, awaiting consent, active, suspended, ended).</summary>
    /// <param name="status">The new state.</param>
    /// <param name="endReason">For <see cref="SessionStatus.Ended"/>: why (e.g. <c>ended_by_customer</c>), otherwise <c>null</c>.</param>
    void OnStatusChanged(SessionStatus status, string? endReason);

    /// <summary>
    /// The key exchange finished: payloads can be sent now. <paramref name="securityCode"/> is shown so the supporter
    /// can compare it with the code on the customer's screen. Called again after every new key exchange (e.g. after
    /// the agent reconnected).
    /// </summary>
    void OnReady(string securityCode);

    /// <summary>
    /// The connection to the server was lost; a new one is tried for a while. Keys are gone, transfers in progress are lost.
    /// The next state change says that it worked.
    /// </summary>
    void OnReconnecting();

    /// <summary>Somebody joined or left the session, or mouse and keyboard changed hands.</summary>
    void OnParticipantsChanged(ParticipantsView participants);

    /// <summary>A decrypted payload from the agent (already checked: authentic, in order, on the right channel).</summary>
    void OnPayload(SessionPayload payload);

    /// <summary>An error from the server (<c>ErrorCodes</c>) or of the key exchange (<see cref="ViewerErrors"/>).</summary>
    void OnError(string code);
}
