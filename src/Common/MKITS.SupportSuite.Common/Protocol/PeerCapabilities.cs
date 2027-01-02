// SPDX-License-Identifier: AGPL-3.0-only
// Copyright (C) MK-ITSolutions and contributors

namespace MKITS.SupportSuite.Common.Protocol;

/// <summary>Optional features a peer announces in <c>Hello.capabilities</c> (docs/protocol.md §6).</summary>
public static class PeerCapabilities
{
    /// <summary>
    /// Agents: a viewer that comes back after a lost connection keeps the customer's consent
    /// (<c>ViewerJoined.previous_viewer_ids</c>). Without it the customer is asked again.
    /// </summary>
    public const string ViewerResume = "viewer.resume";
}
