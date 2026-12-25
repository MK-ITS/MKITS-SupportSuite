// SPDX-License-Identifier: AGPL-3.0-only
// Copyright (C) MK-ITSolutions and contributors

using System.Data;
using Microsoft.AspNetCore.Identity;
using Microsoft.EntityFrameworkCore;
using MKITS.SupportSuite.Server.Features.Audit;
using MKITS.SupportSuite.Server.Features.Notifications;
using MKITS.SupportSuite.Server.Infrastructure.Data;

namespace MKITS.SupportSuite.Server.Features.Identity;

/// <summary>
/// Outcome of <see cref="AdminRecovery.RecoverAsync"/>; <see cref="Password"/> is shown once. When recovered, <see cref="Errors"/>
/// holds warnings (audit entry or e-mail failed) – the account is recovered all the same.
/// </summary>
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
public sealed class AdminRecovery(
    UserManager<MkitsUser> userManager, MkitsDbContext db, IAuditLog auditLog, AdminNotificationDispatcher notifications)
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

        // All changes in one transaction: a failure leaves the account exactly as it was (old password included), never
        // with a new password nobody was shown. The password comes last; resetting it also renews the security stamp,
        // which ends every other login of the account.
        await using (var transaction = await db.Database.BeginTransactionAsync(IsolationLevel.Serializable, cancellationToken).ConfigureAwait(false))
        {
            var steps = new List<Func<Task<IdentityResult>>>
            {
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
                // The token is made here: the steps before renewed the security stamp, which an earlier token depends on.
                async () => await userManager.ResetPasswordAsync(
                    user, await userManager.GeneratePasswordResetTokenAsync(user).ConfigureAwait(false), password).ConfigureAwait(false),
            };
            foreach (var step in steps)
            {
                var result = await step().ConfigureAwait(false);
                if (!result.Succeeded)
                {
                    return new AdminRecoveryResult(AdminRecoveryStatus.Failed, Errors: [.. result.Errors.Select(e => e.Description)]);
                }
            }

            await transaction.CommitAsync(cancellationToken).ConfigureAwait(false);
        }

        // From here on the password is changed: whatever fails now, the operator must still be shown it.
        var warnings = new List<string>();
        try
        {
            await auditLog.WriteAsync(new AuditEntry(
                AuditEventTypes.UserRecovered, AuditActorType.System, TargetType: "user", TargetId: user.Id.ToString(),
                Details: new Dictionary<string, string?> { ["via"] = "command_line" }), cancellationToken).ConfigureAwait(false);
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            warnings.Add("The audit entry could not be written: " + ex.Message);
        }

        try
        {
            await notifications.DeliverAsync(AdminNotification.AdminRecovered(user.UserName ?? userName), cancellationToken).ConfigureAwait(false);
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            warnings.Add("The Admins could not be told by e-mail: " + ex.Message);
        }

        return new AdminRecoveryResult(AdminRecoveryStatus.Recovered, password, warnings);
    }
}
