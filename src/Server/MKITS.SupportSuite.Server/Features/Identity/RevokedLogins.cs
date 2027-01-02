// SPDX-License-Identifier: AGPL-3.0-only
// Copyright (C) MK-ITSolutions and contributors

using System.Collections.Concurrent;
using System.Data.Common;
using System.Globalization;
using System.Security.Claims;
using Microsoft.AspNetCore.Identity;
using Microsoft.EntityFrameworkCore;
using MKITS.SupportSuite.Server.Infrastructure.Data;

namespace MKITS.SupportSuite.Server.Features.Identity;

/// <summary>
/// Logins that were logged out. Logging out only deletes the browser's cookie: pages still open in other tabs keep
/// their login, and a copied cookie keeps working. Every login carries an id (<see cref="ClaimType"/>); a logged-out one
/// is refused everywhere, while the user's logins on other computers stay valid. Answers come from memory; the ids are
/// also stored (as Identity user tokens), so a restart does not accept a copied cookie again.
/// </summary>
public sealed partial class RevokedLogins(IDbContextFactory<MkitsDbContext> dbFactory, TimeProvider timeProvider, ILogger<RevokedLogins> logger)
{
    public const string ClaimType = "mkits:login";

    /// <summary>
    /// A refused cookie is never renewed, so it is worthless when its own lifetime (8 hours) is over; the rest covers
    /// pages that stay open for days.
    /// </summary>
    public static readonly TimeSpan Retention = TimeSpan.FromDays(30);

    /// <summary>The "login provider" of the stored tokens: name = login id, value = time in UTC ticks.</summary>
    internal const string TokenProvider = "[MkitsRevokedLogin]";

    private readonly ConcurrentDictionary<string, DateTimeOffset> _revoked = new(StringComparer.Ordinal);

    public static Claim NewLoginClaim() => new(ClaimType, Guid.NewGuid().ToString("N"));

    /// <summary>Whether the login was logged out. Cookies without a login id are refused by the cookie validation.</summary>
    public bool IsRevoked(ClaimsPrincipal? principal) => IsRevoked(principal?.FindFirstValue(ClaimType));

    /// <summary>Whether the login with this id was logged out.</summary>
    public bool IsRevoked(string? loginId) => loginId is not null && _revoked.ContainsKey(loginId);

    /// <summary>Reads the stored ids. Call at startup.</summary>
    public async Task LoadAsync(CancellationToken cancellationToken = default)
    {
        await using var db = await dbFactory.CreateDbContextAsync(cancellationToken).ConfigureAwait(false);
        foreach (var token in await db.UserTokens.AsNoTracking().Where(t => t.LoginProvider == TokenProvider).ToListAsync(cancellationToken).ConfigureAwait(false))
        {
            _revoked[token.Name] = TimeOf(token);
        }
    }

    /// <summary>
    /// Ends this login. Takes effect at once; if storing it fails, only a restart would accept it again, which is no
    /// reason to refuse the logout.
    /// </summary>
    public async Task RevokeAsync(ClaimsPrincipal principal, Guid userId)
    {
        ArgumentNullException.ThrowIfNull(principal);
        if (principal.FindFirstValue(ClaimType) is not { } login)
        {
            return;
        }

        var now = timeProvider.GetUtcNow();
        if (!_revoked.TryAdd(login, now))
        {
            return; // logged out in two tabs at the same moment
        }

        try
        {
            await using var db = await dbFactory.CreateDbContextAsync().ConfigureAwait(false);
            var stored = await db.UserTokens.Where(t => t.LoginProvider == TokenProvider).ToListAsync().ConfigureAwait(false);
            foreach (var old in stored.Where(t => TimeOf(t) + Retention <= now))
            {
                db.UserTokens.Remove(old);
                _revoked.TryRemove(old.Name, out _);
            }

            db.UserTokens.Add(new IdentityUserToken<Guid>
            {
                UserId = userId,
                LoginProvider = TokenProvider,
                Name = login,
                Value = now.UtcTicks.ToString(CultureInfo.InvariantCulture),
            });
            await db.SaveChangesAsync().ConfigureAwait(false);
        }
        catch (Exception ex) when (ex is DbUpdateException or DbException)
        {
            LogNotStored(logger, ex);
        }
    }

    private static DateTimeOffset TimeOf(IdentityUserToken<Guid> token) =>
        long.TryParse(token.Value, NumberStyles.None, CultureInfo.InvariantCulture, out var ticks) && ticks <= DateTimeOffset.MaxValue.UtcTicks
            ? new DateTimeOffset(ticks, TimeSpan.Zero)
            : DateTimeOffset.MinValue;

    [LoggerMessage(Level = LogLevel.Warning, Message = "A logged-out login could not be stored: after a restart, a copy of its cookie would be accepted until it expires")]
    private static partial void LogNotStored(ILogger logger, Exception exception);
}
