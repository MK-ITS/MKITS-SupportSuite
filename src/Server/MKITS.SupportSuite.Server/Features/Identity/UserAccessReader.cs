// SPDX-License-Identifier: AGPL-3.0-only
// Copyright (C) MK-ITSolutions and contributors

using System.Security.Claims;
using Microsoft.AspNetCore.Identity;
using Microsoft.Extensions.Options;

namespace MKITS.SupportSuite.Server.Features.Identity;

/// <summary>What a logged-in user may do at this moment (the same rules as <see cref="Policies"/>).</summary>
public sealed record UserAccess(Guid UserId, bool IsSupporter, bool IsAdmin)
{
    public static readonly UserAccess None = new(Guid.Empty, false, false);
}

/// <summary>
/// Reads a user's access from the database, not from the login. An interactive page is authorized once, when it is
/// opened, and then refreshes itself for hours: it asks here before every reload and action, so the page of a disabled
/// user, or of a former Admin, stops showing sessions and devices.
/// </summary>
public sealed class UserAccessReader(
    IServiceScopeFactory scopeFactory, IOptions<IdentityOptions> identity, IOptionsMonitor<SecurityOptions> security, RevokedLogins revokedLogins)
{
    public async Task<UserAccess> GetAsync(ClaimsPrincipal principal)
    {
        ArgumentNullException.ThrowIfNull(principal);

        // Its own scope: a page's scope lives as long as the page and would return the user as first loaded.
        await using var scope = scopeFactory.CreateAsyncScope();
        var users = scope.ServiceProvider.GetRequiredService<UserManager<MkitsUser>>();
        if (await FindValidUserAsync(users, identity.Value, revokedLogins, principal).ConfigureAwait(false) is not { } user)
        {
            return UserAccess.None;
        }

        var roles = await users.GetRolesAsync(user).ConfigureAwait(false);
        var isAdmin = roles.Contains(Roles.Admin);
        return new UserAccess(
            user.Id,
            IsSupporter: (isAdmin || roles.Contains(Roles.User)) && (user.TwoFactorEnabled || !security.CurrentValue.RequireTwoFactorForUsers),
            IsAdmin: isAdmin && user.TwoFactorEnabled);
    }

    /// <summary>The login to bind a viewer to; <c>null</c> for a login without a security stamp or an id (never valid).</summary>
    public LoginReference? LoginOf(ClaimsPrincipal principal)
    {
        ArgumentNullException.ThrowIfNull(principal);
        return principal.FindFirstValue(identity.Value.ClaimsIdentity.SecurityStampClaimType) is { } stamp
            && principal.FindFirstValue(RevokedLogins.ClaimType) is { } loginId
            ? new LoginReference(stamp, loginId)
            : null;
    }

    /// <summary>
    /// The user of a login that is still valid: not logged out (in another tab) and not disabled, and the security stamp is unchanged (it changes with the
    /// password, the role, the two-factor set-up and when the user is disabled).
    /// </summary>
    internal static async Task<MkitsUser?> FindValidUserAsync(
        UserManager<MkitsUser> users, IdentityOptions options, RevokedLogins revokedLogins, ClaimsPrincipal principal)
    {
        if (revokedLogins.IsRevoked(principal))
        {
            return null;
        }

        var user = await users.GetUserAsync(principal).ConfigureAwait(false);
        if (user is null || user.IsDisabled)
        {
            return null;
        }

        var stamp = principal.FindFirstValue(options.ClaimsIdentity.SecurityStampClaimType);
        return string.Equals(stamp, await users.GetSecurityStampAsync(user).ConfigureAwait(false), StringComparison.Ordinal) ? user : null;
    }
}
