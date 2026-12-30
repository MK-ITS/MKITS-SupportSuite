// SPDX-License-Identifier: AGPL-3.0-only
// Copyright (C) MK-ITSolutions and contributors

using System.Security.Claims;
using Microsoft.AspNetCore.Authentication;
using Microsoft.AspNetCore.Identity;
using Microsoft.Extensions.Options;

namespace MKITS.SupportSuite.Server.Features.Identity;

/// <summary>
/// Sign-in manager that additionally refuses disabled users (<see cref="MkitsUser.IsDisabled"/>).
/// This also applies when an existing cookie is revalidated, so disabling a user logs them out everywhere.
/// </summary>
public sealed class MkitsSignInManager(
    UserManager<MkitsUser> userManager,
    IHttpContextAccessor contextAccessor,
    IUserClaimsPrincipalFactory<MkitsUser> claimsFactory,
    IOptions<IdentityOptions> optionsAccessor,
    ILogger<SignInManager<MkitsUser>> logger,
    IAuthenticationSchemeProvider schemes,
    IUserConfirmation<MkitsUser> confirmation)
    : SignInManager<MkitsUser>(userManager, contextAccessor, claimsFactory, optionsAccessor, logger, schemes, confirmation)
{
    public override async Task<bool> CanSignInAsync(MkitsUser user)
    {
        ArgumentNullException.ThrowIfNull(user);
        return !user.IsDisabled && await base.CanSignInAsync(user).ConfigureAwait(false);
    }

    /// <summary>
    /// Every login gets an id, so logging out can end exactly this one (<see cref="RevokedLogins"/>). A renewed cookie
    /// (<see cref="SignInManager{TUser}.RefreshSignInAsync"/>, after a changed password) belongs to the same login.
    /// </summary>
    public override Task SignInWithClaimsAsync(MkitsUser user, AuthenticationProperties? authenticationProperties, IEnumerable<Claim> additionalClaims)
    {
        ArgumentNullException.ThrowIfNull(user);
        var current = Context.User;
        var login = UserManager.GetUserId(current) == user.Id.ToString() ? current.FindFirst(RevokedLogins.ClaimType) : null;
        return base.SignInWithClaimsAsync(user, authenticationProperties, additionalClaims.Append(login?.Clone() ?? RevokedLogins.NewLoginClaim()));
    }
}
