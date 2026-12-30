// SPDX-License-Identifier: AGPL-3.0-only
// Copyright (C) MK-ITSolutions and contributors

namespace MKITS.SupportSuite.Server.Features.IpBans;

/// <summary>A change of the lists that can take someone's own access away (<see cref="IpBanService.LocksOut"/>).</summary>
public enum IpListChange
{
    Ban,
    Deny,
    RemoveAllow,
}
