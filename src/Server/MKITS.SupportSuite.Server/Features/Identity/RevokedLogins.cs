// SPDX-License-Identifier: AGPL-3.0-only
// Copyright (C) MK-ITSolutions and contributors

using System.Collections.Concurrent;
using System.Security.Claims;

namespace MKITS.SupportSuite.Server.Features.Identity;

/// <summary>
/// Logins that were logged out. Logging out only deletes the browser's cookie: pages still open in other tabs keep
/// their login, and a copied cookie keeps working. Every login carries an id (<see cref="ClaimType"/>); a logged-out one
/// is refused everywhere, while the user's logins on other computers stay valid. Kept in memory: open pages do not
/// outlive the server either, only a copied cookie would be accepted again after a restart (until it expires).
/// </summary>
public sealed class RevokedLogins(TimeProvider timeProvider)
{
    public const string ClaimType = "mkits:login";

    /// <summary>Longer than any page stays open; the cookie itself expires after hours without use.</summary>
    public static readonly TimeSpan Retention = TimeSpan.FromDays(30);

    private readonly ConcurrentDictionary<string, DateTimeOffset> _revoked = new(StringComparer.Ordinal);

    public static Claim NewLoginClaim() => new(ClaimType, Guid.NewGuid().ToString("N"));

    public void Revoke(ClaimsPrincipal principal)
    {
        ArgumentNullException.ThrowIfNull(principal);
        var now = timeProvider.GetUtcNow();
        foreach (var (id, at) in _revoked)
        {
            if (at + Retention <= now)
            {
                _revoked.TryRemove(id, out _);
            }
        }

        if (principal.FindFirstValue(ClaimType) is { } login)
        {
            _revoked[login] = now;
        }
    }

    /// <summary>A login without an id (from before this check existed) counts as valid.</summary>
    public bool IsRevoked(ClaimsPrincipal? principal) => principal?.FindFirstValue(ClaimType) is { } login && _revoked.ContainsKey(login);
}
