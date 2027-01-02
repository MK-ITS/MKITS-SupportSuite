// SPDX-License-Identifier: AGPL-3.0-only
// Copyright (C) MK-ITSolutions and contributors

using System.Security.Cryptography;
using Microsoft.AspNetCore.Identity;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Storage;
using MKITS.SupportSuite.Common.Text;
using MKITS.SupportSuite.Server.Features.Audit;
using MKITS.SupportSuite.Server.Features.Sessions;
using MKITS.SupportSuite.Server.Infrastructure.Data;
using MKITS.SupportSuite.Server.Infrastructure.Localization;

namespace MKITS.SupportSuite.Server.Features.Identity;

/// <summary>One row of the user list in the admin UI.</summary>
public sealed record UserSummary(
    Guid Id,
    string UserName,
    string Email,
    string DisplayName,
    string Role,
    bool TwoFactorEnabled,
    bool IsDisabled,
    bool IsLockedOut,
    DateTimeOffset? LastLoginAt);

/// <summary>Outcome of an administrative action. <see cref="Secret"/> is shown once (e.g. a generated password).</summary>
public sealed record AdminActionResult(bool Succeeded, IReadOnlyList<string> Errors, string? Secret = null)
{
    public static AdminActionResult Ok(string? secret = null) => new(true, [], secret);

    public static AdminActionResult Fail(params string[] errors) => new(false, errors);
}

/// <summary>
/// User management for Admins. Every action is audited; Admins cannot lock themselves out
/// (no self-disable/-demotion/-deletion, the last active Admin is protected). Whatever ends the user's logins also ends
/// their connections to live sessions (<see cref="LoginReference"/>).
/// <para>
/// Every action works in a service scope of its own. The admin page's scope lives as long as the page is open, and the
/// user manager of such a scope keeps returning the users as it first loaded them: the last-Admin rule was checked
/// against an Admin another Admin had meanwhile disabled, and changes to a user who had signed in since failed.
/// </para>
/// </summary>
/// <remarks>Error values are resource keys (prefix <c>Admin_Error_</c>) or already localized Identity error texts.</remarks>
public sealed class UserAdministration(
    IServiceScopeFactory scopeFactory, IAuditLog auditLog, ClientConnectionInfo client, TimeProvider timeProvider, AccessChanges accessChanges,
    SessionService sessions)
{
    public const string ErrorSelf = "Admin_Error_Self";
    public const string ErrorLastAdmin = "Admin_Error_LastAdmin";
    public const string ErrorNotFound = "Admin_Error_NotFound";
    public const string ErrorInvalidRole = "Admin_Error_InvalidRole";
    public const string ErrorRequired = "Setup_Error_Required";

    /// <summary>Longest display name (also the column's length).</summary>
    public const int MaxDisplayNameLength = 100;

    /// <summary>Detail of <see cref="AuditEventTypes.UserDeleted"/>; the audit log page reads the name from it.</summary>
    internal const string UserNameDetail = "userName";

    private const string PasswordAlphabet = "ABCDEFGHJKLMNPQRSTUVWXYZabcdefghijkmnopqrstuvwxyz23456789";
    private const int GeneratedPasswordLength = 20;

    /// <summary>
    /// Serializes the changes the last-Admin rule depends on (disable, role, delete). Without it, two Admins disabling or demoting
    /// each other at the same moment would both pass the check and leave no Admin; the server is a single instance.
    /// </summary>
    private static readonly SemaphoreSlim AdminChanges = new(1, 1);

    public async Task<IReadOnlyList<UserSummary>> ListAsync(CancellationToken cancellationToken = default)
    {
        await using var scope = scopeFactory.CreateAsyncScope();
        var userManager = UsersOf(scope);
        var users = await userManager.Users.AsNoTracking().ToListAsync(cancellationToken).ConfigureAwait(false);
        var now = timeProvider.GetUtcNow();
        var result = new List<UserSummary>(users.Count);
        foreach (var user in users.OrderBy(u => u.UserName, NameOrder.Comparer))
        {
            var isAdmin = await userManager.IsInRoleAsync(user, Roles.Admin).ConfigureAwait(false);
            result.Add(new UserSummary(
                user.Id, user.UserName ?? string.Empty, user.Email ?? string.Empty, user.DisplayName,
                isAdmin ? Roles.Admin : Roles.User, user.TwoFactorEnabled, user.IsDisabled,
                user.LockoutEnd is { } end && end > now, user.LastLoginAt));
        }

        return result;
    }

    /// <summary>Creates a user with a generated initial password (returned as <see cref="AdminActionResult.Secret"/>).</summary>
    public async Task<AdminActionResult> CreateAsync(Guid actorId, string userName, string email, string displayName, string role, string? uiCulture)
    {
        if (!Roles.All.Contains(role))
        {
            return AdminActionResult.Fail(ErrorInvalidRole);
        }

        var user = new MkitsUser
        {
            Id = Guid.CreateVersion7(),
            UserName = userName.Trim(),
            Email = email.Trim(),
            DisplayName = CleanDisplayName(displayName) ?? CleanDisplayName(userName) ?? string.Empty,
            UiCulture = CultureCookie.IsSupported(uiCulture) ? uiCulture : null,
            CreatedAt = timeProvider.GetUtcNow(),
        };

        await using var scope = scopeFactory.CreateAsyncScope();
        var userManager = UsersOf(scope);

        // All or nothing: an account without a role could not be used, and its name would be taken for the next try.
        await using var transaction = await BeginAsync(scope).ConfigureAwait(false);
        var password = GeneratePassword();
        var created = await userManager.CreateAsync(user, password).ConfigureAwait(false);
        if (!created.Succeeded)
        {
            return FromIdentity(created);
        }

        var roleResult = await userManager.AddToRoleAsync(user, role).ConfigureAwait(false);
        if (!roleResult.Succeeded)
        {
            return FromIdentity(roleResult);
        }

        await transaction.CommitAsync().ConfigureAwait(false);

        await AuditAsync(AuditEventTypes.UserCreated, actorId, user.Id, ("role", role)).ConfigureAwait(false);
        return AdminActionResult.Ok(password);
    }

    /// <summary>
    /// Changes a user's names and e-mail address; the user stays logged in. In sessions they are in, the customer keeps
    /// seeing the name that was shown when asked for consent.
    /// </summary>
    public async Task<AdminActionResult> EditAsync(Guid actorId, Guid userId, string? userName, string? email, string? displayName)
    {
        if (string.IsNullOrWhiteSpace(userName) || string.IsNullOrWhiteSpace(email) || CleanDisplayName(displayName) is not { } newDisplayName)
        {
            return AdminActionResult.Fail(ErrorRequired);
        }

        await using var scope = scopeFactory.CreateAsyncScope();
        var userManager = UsersOf(scope);
        var user = await userManager.FindByIdAsync(userId.ToString()).ConfigureAwait(false);
        if (user is null)
        {
            return AdminActionResult.Fail(ErrorNotFound);
        }

        var changes = new List<(string Key, string? Value)>();
        if (user.UserName != userName.Trim())
        {
            changes.Add(("previousUserName", user.UserName));
            user.UserName = userName.Trim();
            changes.Add(("userName", user.UserName));
        }

        if (user.DisplayName != newDisplayName)
        {
            changes.Add(("previousDisplayName", user.DisplayName));
            user.DisplayName = newDisplayName;
            changes.Add(("displayName", user.DisplayName));
        }

        if (user.Email != email.Trim())
        {
            user.Email = email.Trim();
            changes.Add(("email", "changed"));
        }

        if (changes.Count == 0)
        {
            return AdminActionResult.Ok();
        }

        // UpdateAsync validates all three (unique, allowed characters) and keeps the security stamp, unlike SetUserNameAsync
        // and SetEmailAsync: a corrected typo must not log the user out or end their sessions.
        var result = await userManager.UpdateAsync(user).ConfigureAwait(false);
        if (!result.Succeeded)
        {
            return FromIdentity(result);
        }

        await AuditAsync(AuditEventTypes.UserChanged, actorId, userId, [.. changes]).ConfigureAwait(false);
        return AdminActionResult.Ok();
    }

    /// <summary>
    /// Deletes a user with their login, second factor and permissions. Sessions, recordings and audit entries stay until
    /// their retention ends; the audit entry of the deletion keeps the user name, so they can still be told apart.
    /// </summary>
    public async Task<AdminActionResult> DeleteAsync(Guid actorId, Guid userId)
    {
        if (actorId == userId)
        {
            return AdminActionResult.Fail(ErrorSelf);
        }

        await AdminChanges.WaitAsync().ConfigureAwait(false);
        try
        {
            return await DeleteCoreAsync(actorId, userId).ConfigureAwait(false);
        }
        finally
        {
            AdminChanges.Release();
        }
    }

    private async Task<AdminActionResult> DeleteCoreAsync(Guid actorId, Guid userId)
    {
        await using var scope = scopeFactory.CreateAsyncScope();
        var userManager = UsersOf(scope);
        var user = await userManager.FindByIdAsync(userId.ToString()).ConfigureAwait(false);
        if (user is null)
        {
            return AdminActionResult.Fail(ErrorNotFound);
        }

        if (await IsLastActiveAdminAsync(userManager, user).ConfigureAwait(false))
        {
            return AdminActionResult.Fail(ErrorLastAdmin);
        }

        var result = await userManager.DeleteAsync(user).ConfigureAwait(false);
        if (!result.Succeeded)
        {
            return FromIdentity(result);
        }

        accessChanges.Notify(); // out of live sessions
        await sessions.RevokeUnusedCodesAsync(userId, actorId).ConfigureAwait(false); // before the audit write, which may fail
        await AuditAsync(AuditEventTypes.UserDeleted, actorId, userId, (UserNameDetail, user.UserName)).ConfigureAwait(false);
        return AdminActionResult.Ok();
    }

    public async Task<AdminActionResult> SetDisabledAsync(Guid actorId, Guid userId, bool disabled)
    {
        if (actorId == userId)
        {
            return AdminActionResult.Fail(ErrorSelf);
        }

        await AdminChanges.WaitAsync().ConfigureAwait(false);
        try
        {
            return await SetDisabledCoreAsync(actorId, userId, disabled).ConfigureAwait(false);
        }
        finally
        {
            AdminChanges.Release();
        }
    }

    private async Task<AdminActionResult> SetDisabledCoreAsync(Guid actorId, Guid userId, bool disabled)
    {
        await using var scope = scopeFactory.CreateAsyncScope();
        var userManager = UsersOf(scope);
        var user = await userManager.FindByIdAsync(userId.ToString()).ConfigureAwait(false);
        if (user is null)
        {
            return AdminActionResult.Fail(ErrorNotFound);
        }

        if (disabled && await IsLastActiveAdminAsync(userManager, user).ConfigureAwait(false))
        {
            return AdminActionResult.Fail(ErrorLastAdmin);
        }

        // Stored together with the new security stamp, which invalidates cookies, interactive circuits and viewers.
        user.IsDisabled = disabled;
        var result = await userManager.UpdateSecurityStampAsync(user).ConfigureAwait(false);
        if (!result.Succeeded)
        {
            return FromIdentity(result);
        }

        // Removes the user from live sessions: right after the commit, not after the audit write, which may fail.
        accessChanges.Notify();
        if (disabled)
        {
            await sessions.RevokeUnusedCodesAsync(userId, actorId).ConfigureAwait(false);
        }

        await AuditAsync(disabled ? AuditEventTypes.UserDisabled : AuditEventTypes.UserChanged, actorId, userId, ("disabled", disabled ? "true" : "false")).ConfigureAwait(false);
        return AdminActionResult.Ok();
    }

    public async Task<AdminActionResult> SetRoleAsync(Guid actorId, Guid userId, string role)
    {
        if (!Roles.All.Contains(role))
        {
            return AdminActionResult.Fail(ErrorInvalidRole);
        }

        if (actorId == userId)
        {
            return AdminActionResult.Fail(ErrorSelf);
        }

        await AdminChanges.WaitAsync().ConfigureAwait(false);
        try
        {
            return await SetRoleCoreAsync(actorId, userId, role).ConfigureAwait(false);
        }
        finally
        {
            AdminChanges.Release();
        }
    }

    private async Task<AdminActionResult> SetRoleCoreAsync(Guid actorId, Guid userId, string role)
    {
        await using var scope = scopeFactory.CreateAsyncScope();
        var userManager = UsersOf(scope);
        var user = await userManager.FindByIdAsync(userId.ToString()).ConfigureAwait(false);
        if (user is null)
        {
            return AdminActionResult.Fail(ErrorNotFound);
        }

        if (role != Roles.Admin && await IsLastActiveAdminAsync(userManager, user).ConfigureAwait(false))
        {
            return AdminActionResult.Fail(ErrorLastAdmin);
        }

        // All or nothing: never without any role, and never a new role while the logins (and viewers) of the old one last.
        await using var transaction = await BeginAsync(scope).ConfigureAwait(false);
        var currentRoles = await userManager.GetRolesAsync(user).ConfigureAwait(false);
        if (!currentRoles.Contains(role))
        {
            var added = await userManager.AddToRoleAsync(user, role).ConfigureAwait(false);
            if (!added.Succeeded)
            {
                return FromIdentity(added);
            }
        }

        var others = currentRoles.Where(r => r != role).ToList();
        var result = others.Count == 0 ? IdentityResult.Success : await userManager.RemoveFromRolesAsync(user, others).ConfigureAwait(false);
        if (result.Succeeded)
        {
            result = await userManager.UpdateSecurityStampAsync(user).ConfigureAwait(false);
        }

        if (!result.Succeeded)
        {
            return FromIdentity(result);
        }

        await transaction.CommitAsync().ConfigureAwait(false);
        accessChanges.Notify(); // the logins of the old role ended; a former Admin keeps only what the groups grant
        await AuditAsync(AuditEventTypes.UserChanged, actorId, userId, ("role", role)).ConfigureAwait(false);
        return AdminActionResult.Ok();
    }

    /// <summary>Removes the authenticator; the user has to set up 2FA again at the next login.</summary>
    public async Task<AdminActionResult> ResetTwoFactorAsync(Guid actorId, Guid userId)
    {
        if (actorId == userId)
        {
            return AdminActionResult.Fail(ErrorSelf);
        }

        await using var scope = scopeFactory.CreateAsyncScope();
        var userManager = UsersOf(scope);
        var user = await userManager.FindByIdAsync(userId.ToString()).ConfigureAwait(false);
        if (user is null)
        {
            return AdminActionResult.Fail(ErrorNotFound);
        }

        // All or nothing: never "done" while the old authenticator still works, never an error with 2FA already off.
        await using var transaction = await BeginAsync(scope).ConfigureAwait(false);
        var result = await userManager.SetTwoFactorEnabledAsync(user, false).ConfigureAwait(false);
        if (result.Succeeded)
        {
            result = await userManager.ResetAuthenticatorKeyAsync(user).ConfigureAwait(false);
        }

        if (result.Succeeded)
        {
            result = await userManager.UpdateSecurityStampAsync(user).ConfigureAwait(false);
        }

        if (!result.Succeeded)
        {
            return FromIdentity(result);
        }

        await transaction.CommitAsync().ConfigureAwait(false);
        accessChanges.Notify();
        await AuditAsync(AuditEventTypes.UserChanged, actorId, userId, ("twoFactor", "reset")).ConfigureAwait(false);
        return AdminActionResult.Ok();
    }

    /// <summary>Sets a new generated password (returned once) and unlocks the account.</summary>
    public async Task<AdminActionResult> ResetPasswordAsync(Guid actorId, Guid userId)
    {
        if (actorId == userId)
        {
            return AdminActionResult.Fail(ErrorSelf);
        }

        await using var scope = scopeFactory.CreateAsyncScope();
        var userManager = UsersOf(scope);
        var user = await userManager.FindByIdAsync(userId.ToString()).ConfigureAwait(false);
        if (user is null)
        {
            return AdminActionResult.Fail(ErrorNotFound);
        }

        var password = GeneratePassword();
        var token = await userManager.GeneratePasswordResetTokenAsync(user).ConfigureAwait(false);
        var result = await userManager.ResetPasswordAsync(user, token, password).ConfigureAwait(false);
        if (!result.Succeeded)
        {
            return FromIdentity(result);
        }

        accessChanges.Notify(); // whoever used the old password is out of live sessions as well
        await userManager.SetLockoutEndDateAsync(user, null).ConfigureAwait(false);
        await userManager.ResetAccessFailedCountAsync(user).ConfigureAwait(false);
        await AuditAsync(AuditEventTypes.UserChanged, actorId, userId, ("password", "reset")).ConfigureAwait(false);
        return AdminActionResult.Ok(password);
    }

    /// <summary>A display name as it is stored: customers see it when asked for consent. <c>null</c> if nothing is left.</summary>
    internal static string? CleanDisplayName(string? displayName) => DisplayText.Clean(displayName, MaxDisplayNameLength);

    internal static string GeneratePassword() => RandomNumberGenerator.GetString(PasswordAlphabet, GeneratedPasswordLength);

    private static UserManager<MkitsUser> UsersOf(AsyncServiceScope scope) => scope.ServiceProvider.GetRequiredService<UserManager<MkitsUser>>();

    /// <summary>A transaction for the scope's user manager; rolled back unless committed.</summary>
    private static Task<IDbContextTransaction> BeginAsync(AsyncServiceScope scope) =>
        scope.ServiceProvider.GetRequiredService<MkitsDbContext>().Database.BeginTransactionAsync();

    private static async Task<bool> IsLastActiveAdminAsync(UserManager<MkitsUser> userManager, MkitsUser user)
    {
        if (!await userManager.IsInRoleAsync(user, Roles.Admin).ConfigureAwait(false))
        {
            return false;
        }

        var admins = await userManager.GetUsersInRoleAsync(Roles.Admin).ConfigureAwait(false);
        return admins.Count(a => !a.IsDisabled) <= 1;
    }

    private Task AuditAsync(string eventType, Guid actorId, Guid targetId, params (string Key, string? Value)[] details) =>
        auditLog.WriteAsync(new AuditEntry(
            eventType, AuditActorType.User, ActorId: actorId.ToString(), Ip: client.RemoteIp?.ToString(),
            TargetType: "user", TargetId: targetId.ToString(),
            Details: details.ToDictionary(d => d.Key, d => d.Value)));

    private static AdminActionResult FromIdentity(IdentityResult result) =>
        AdminActionResult.Fail(result.Errors.Select(e => e.Description).ToArray());
}
