// SPDX-License-Identifier: AGPL-3.0-only
// Copyright (C) MK-ITSolutions and contributors

namespace MKITS.SupportSuite.Server.Features.Identity;

/// <summary>
/// The login a viewer was opened with. A viewer's connection carries no cookie and would otherwise outlive the login by
/// hours: whatever ends a login – logging out, a changed or reset password, a changed second factor – also ends the
/// connections to live sessions made with it. Not a record: its text must not show the security stamp.
/// </summary>
/// <param name="securityStamp">The user's security stamp at that time; changes with the password, the role and the second factor.</param>
/// <param name="loginId">The id of the login (<see cref="RevokedLogins.ClaimType"/>), revoked by logging out.</param>
public sealed class LoginReference(string securityStamp, string? loginId)
{
    public string SecurityStamp { get; } = securityStamp;

    public string? LoginId { get; } = loginId;
}
