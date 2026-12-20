// SPDX-License-Identifier: AGPL-3.0-only
// Copyright (C) MK-ITSolutions and contributors

using System.Globalization;
using Microsoft.AspNetCore.Identity;

namespace MKITS.SupportSuite.Server.Features.Identity;

/// <summary>
/// The authenticator-app (TOTP) check of ASP.NET Core Identity, but every code works only once. Identity accepts a
/// code for about two and a half minutes and as often as it is entered, so a code seen over the user's shoulder, in a
/// screen recording or by a phishing page could be used again within that time (RFC 6238 §5.2 asks verifiers to reject
/// a second use). Replaces the <see cref="TokenOptions.DefaultAuthenticatorProvider"/> registration.
/// </summary>
public sealed class SingleUseAuthenticatorTokenProvider(UsedAuthenticatorCodes usedCodes) : AuthenticatorTokenProvider<MkitsUser>
{
    public override async Task<bool> ValidateAsync(string purpose, string token, UserManager<MkitsUser> manager, MkitsUser user)
    {
        ArgumentNullException.ThrowIfNull(manager);
        if (!await base.ValidateAsync(purpose, token, manager, user).ConfigureAwait(false)
            || !int.TryParse(token, NumberStyles.Integer, CultureInfo.InvariantCulture, out var code))
        {
            return false;
        }

        // The code as a number, as Identity compares it: " 012345" and "12345" are the same code.
        return usedCodes.TryUse(await manager.GetUserIdAsync(user).ConfigureAwait(false), code);
    }
}

/// <summary>
/// Authenticator codes accepted recently, per user. Kept in memory: the server is a single instance, and a code is
/// worthless after its validity window anyway; a restart within those minutes is the only gap.
/// </summary>
public sealed class UsedAuthenticatorCodes(TimeProvider timeProvider)
{
    /// <summary>Longer than Identity's window (the current 30-second step ± 2).</summary>
    public static readonly TimeSpan Retention = TimeSpan.FromMinutes(5);

    private readonly Dictionary<(string UserId, int Code), DateTimeOffset> _used = [];
    private readonly Lock _lock = new();

    /// <summary><c>true</c> the first time a user's code is used, <c>false</c> on every further use within <see cref="Retention"/>.</summary>
    public bool TryUse(string userId, int code)
    {
        ArgumentNullException.ThrowIfNull(userId);
        var now = timeProvider.GetUtcNow();
        lock (_lock)
        {
            // Only accepted codes get here, so the set stays as small as the number of recent sign-ins.
            foreach (var expired in _used.Where(entry => entry.Value <= now).Select(entry => entry.Key).ToList())
            {
                _used.Remove(expired);
            }

            return _used.TryAdd((userId, code), now + Retention);
        }
    }
}
