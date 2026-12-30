// SPDX-License-Identifier: AGPL-3.0-only
// Copyright (C) MK-ITSolutions and contributors

using System.Security.Cryptography;
using Microsoft.AspNetCore.DataProtection;
using Microsoft.AspNetCore.Identity;
using Microsoft.AspNetCore.Identity.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore;
using MKITS.SupportSuite.Server.Infrastructure.Data;

namespace MKITS.SupportSuite.Server.Features.Identity;

/// <summary>
/// The Identity user store, but the second factors – the authenticator key and the recovery codes, which Identity keeps
/// in clear text – are encrypted with Data Protection. A copy of the database alone (support case, stray backup) no
/// longer contains working second factors; whoever has the whole data volume also has the keys.
/// </summary>
public sealed partial class MkitsUserStore(
    MkitsDbContext context, IdentityErrorDescriber describer, IDataProtectionProvider dataProtection, ILogger<MkitsUserStore> logger)
    : UserStore<MkitsUser, IdentityRole<Guid>, MkitsDbContext, Guid>(context, describer)
{
    /// <summary>The login provider under which Identity stores its own tokens (a private constant there).</summary>
    internal const string InternalLoginProvider = "[AspNetUserStore]";

    /// <summary>Marks encrypted values; anything else was written by a version before the encryption.</summary>
    internal const string ProtectedPrefix = "dp1:";

    public override Task SetTokenAsync(MkitsUser user, string loginProvider, string name, string? value, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(user);
        return base.SetTokenAsync(
            user, loginProvider, name, IsSecondFactor(loginProvider) && value is not null ? Protect(user.Id, value) : value, cancellationToken);
    }

    public override async Task<string?> GetTokenAsync(MkitsUser user, string loginProvider, string name, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(user);
        var value = await base.GetTokenAsync(user, loginProvider, name, cancellationToken).ConfigureAwait(false);
        if (value is null || !IsSecondFactor(loginProvider) || !value.StartsWith(ProtectedPrefix, StringComparison.Ordinal))
        {
            return value;
        }

        try
        {
            return Protector(user.Id).Unprotect(value[ProtectedPrefix.Length..]);
        }
        catch (CryptographicException ex)
        {
            // The database was restored without its keys: no second factor, never a way around it. Another Admin (or
            // recover-admin) has to reset the two-factor authentication.
            LogUnreadable(logger, ex, user.Id);
            return null;
        }
    }

    /// <summary>Encrypts what a version before the encryption left in clear text (at startup). Returns the number of values.</summary>
    public async Task<int> ProtectExistingAsync(CancellationToken cancellationToken = default)
    {
        var tokens = await Context.UserTokens
            .Where(t => t.LoginProvider == InternalLoginProvider && t.Value != null && !EF.Functions.Like(t.Value, ProtectedPrefix + "%"))
            .ToListAsync(cancellationToken).ConfigureAwait(false);
        foreach (var token in tokens)
        {
            token.Value = Protect(token.UserId, token.Value!);
        }

        await Context.SaveChangesAsync(cancellationToken).ConfigureAwait(false);
        return tokens.Count;
    }

    private static bool IsSecondFactor(string loginProvider) => string.Equals(loginProvider, InternalLoginProvider, StringComparison.Ordinal);

    private string Protect(Guid userId, string value) => ProtectedPrefix + Protector(userId).Protect(value);

    /// <summary>Bound to the user: a value copied to another user's row cannot be decrypted there.</summary>
    private IDataProtector Protector(Guid userId) => dataProtection.CreateProtector("MKITS.SecondFactor", userId.ToString("N"));

    [LoggerMessage(Level = LogLevel.Error, Message = "The second factor of user {UserId} cannot be decrypted: the Data Protection keys of this database are missing.")]
    private static partial void LogUnreadable(ILogger logger, Exception exception, Guid userId);
}
