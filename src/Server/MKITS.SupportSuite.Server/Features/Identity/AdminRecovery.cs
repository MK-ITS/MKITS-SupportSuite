// SPDX-License-Identifier: AGPL-3.0-only
// Copyright (C) MK-ITSolutions and contributors

using Microsoft.AspNetCore.Identity;
using MKITS.SupportSuite.Server.Features.Audit;
using MKITS.SupportSuite.Server.Features.Notifications;

namespace MKITS.SupportSuite.Server.Features.Identity;

/// <summary>Outcome of <see cref="AdminRecovery.RecoverAsync"/>; <see cref="Password"/> is shown once.</summary>
public sealed record AdminRecoveryResult(AdminRecoveryStatus Status, string? Password = null, IReadOnlyList<string>? Errors = null);

public enum AdminRecoveryStatus
{
    Recovered,
    NotFound,
    NotAdmin,
    Failed,
}

/// <summary>
/// Emergency access for an Admin who lost the password or the second factor (ADR-0038). Only reachable from the server's
/// command line (<c>recover-admin</c>), which needs the same access as reading the setup token from the log: the account
/// gets a new generated password, is unlocked and enabled, its two-factor authentication is removed (set up again at the
/// next login) and its other logins end. Audited as <c>user.recovered</c>; all Admins are told by e-mail, so a recovery
/// nobody asked for is noticed.
/// </summary>
public sealed class AdminRecovery(UserManager<MkitsUser> userManager, IAuditLog auditLog, AdminNotificationDispatcher notifications)
{
    public async Task<AdminRecoveryResult> RecoverAsync(string userName, CancellationToken cancellationToken = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(userName);

        var user = await userManager.FindByNameAsync(userName.Trim()).ConfigureAwait(false);
        if (user is null)
        {
            return new AdminRecoveryResult(AdminRecoveryStatus.NotFound);
        }

        // Only Admins: the command restores access, it does not hand out the role.
        if (!await userManager.IsInRoleAsync(user, Roles.Admin).ConfigureAwait(false))
        {
            return new AdminRecoveryResult(AdminRecoveryStatus.NotAdmin);
        }

        var password = UserAdministration.GeneratePassword();
        var token = await userManager.GeneratePasswordResetTokenAsync(user).ConfigureAwait(false);
        var steps = new List<Func<Task<IdentityResult>>>
        {
            () => userManager.ResetPasswordAsync(user, token, password),
            () => userManager.SetTwoFactorEnabledAsync(user, false),
            () => userManager.ResetAuthenticatorKeyAsync(user),
            async () => await userManager.GetLockoutEnabledAsync(user).ConfigureAwait(false)
                ? await userManager.SetLockoutEndDateAsync(user, null).ConfigureAwait(false)
                : IdentityResult.Success,
            () => userManager.ResetAccessFailedCountAsync(user),
            () =>
            {
                user.IsDisabled = false;
                return userManager.UpdateAsync(user);
            },
            () => userManager.UpdateSecurityStampAsync(user), // ends every other login of the account
        };
        foreach (var step in steps)
        {
            var result = await step().ConfigureAwait(false);
            if (!result.Succeeded)
            {
                return new AdminRecoveryResult(AdminRecoveryStatus.Failed, Errors: [.. result.Errors.Select(e => e.Description)]);
            }
        }

        await auditLog.WriteAsync(new AuditEntry(
            AuditEventTypes.UserRecovered, AuditActorType.System, TargetType: "user", TargetId: user.Id.ToString(),
            Details: new Dictionary<string, string?> { ["via"] = "command_line" }), cancellationToken).ConfigureAwait(false);
        await notifications.DeliverAsync(AdminNotification.AdminRecovered(user.UserName ?? userName), cancellationToken).ConfigureAwait(false);
        return new AdminRecoveryResult(AdminRecoveryStatus.Recovered, password);
    }
}
