// SPDX-License-Identifier: AGPL-3.0-only
// Copyright (C) MK-ITSolutions and contributors

using System.Collections.Concurrent;
using System.Security.Cryptography;
using System.Text;
using MKITS.SupportSuite.Common.Timing;
using MKITS.SupportSuite.Server.Features.Devices;
using MKITS.SupportSuite.Server.Features.Identity;

namespace MKITS.SupportSuite.Server.Features.Sessions;

/// <summary>
/// What a redeemed viewer ticket grants: joining one session as one user with the given permissions, as long as the login
/// it was issued to lasts. Without a login the relay refuses it.
/// </summary>
public sealed record ViewerTicketGrant(
    Guid SessionId, Guid UserId, DevicePermissions Permissions = DevicePermissions.All, LoginReference? Login = null);

/// <summary>
/// One-time, short-lived tickets for the viewer WebSocket (docs/protocol.md §3). The web session (cookie) never
/// reaches the WebSocket; the viewer exchanges a ticket instead. Kept in memory only – a restart ends all
/// sessions anyway. Only hashes are stored.
/// </summary>
public sealed class ViewerTicketStore(TimeProvider timeProvider)
{
    /// <summary>Upper limit of outstanding tickets; protects memory if a logged-in user requests tickets in a loop.</summary>
    internal const int MaxTickets = 10_000;

    /// <summary>
    /// Outstanding tickets per user; issuing more drops that user's oldest. Without it one logged-in user could use up
    /// <see cref="MaxTickets"/> and lock every other supporter out of the viewer (security review F6).
    /// </summary>
    internal const int MaxTicketsPerUser = 20;

    private readonly ConcurrentDictionary<string, Entry> _tickets = new(StringComparer.Ordinal);

    public int Count => _tickets.Count;

    /// <summary>Creates a ticket (256 random bits, base64url).</summary>
    public string Issue(Guid sessionId, Guid userId, TimeSpan lifetime, DevicePermissions permissions = DevicePermissions.All, LoginReference? login = null)
    {
        var now = timeProvider.GetSteadyTime();
        if (_tickets.Count >= MaxTickets)
        {
            Purge();
        }

        if (_tickets.Count >= MaxTickets)
        {
            throw new InvalidOperationException("Too many outstanding viewer tickets.");
        }

        // Used tickets count too (they stay until they expire): the limit keeps bounding what one user can hold.
        var own = _tickets.Where(t => t.Value.Grant.UserId == userId).OrderBy(t => t.Value.ExpiresAt).ToList();
        for (var i = 0; i <= own.Count - MaxTicketsPerUser; i++)
        {
            _tickets.TryRemove(own[i].Key, out _);
        }

        var ticket = Base64Url(RandomNumberGenerator.GetBytes(32));
        _tickets[Hash(ticket)] = new Entry(new ViewerTicketGrant(sessionId, userId, permissions, login), now + lifetime);
        return ticket;
    }

    /// <summary>Consumes a ticket. Returns <c>null</c> if it is unknown, already used or expired.</summary>
    public ViewerTicketGrant? Redeem(string? ticket) => Redeem(ticket, out _);

    /// <summary>
    /// Consumes a ticket. Returns <c>null</c> if it is unknown, already used or expired; <paramref name="genuine"/> tells the
    /// last two apart from an unknown one. Only unknown tickets are evidence of guessing (256 random bits cannot be
    /// guessed): a ticket that expired while the supporter answered the desktop viewer's first-use question, or a link
    /// opened twice, must not count toward an IP ban of the whole team's office.
    /// </summary>
    public ViewerTicketGrant? Redeem(string? ticket, out bool genuine)
    {
        genuine = false;
        if (string.IsNullOrEmpty(ticket) || ticket.Length > 100)
        {
            return null;
        }

        var key = Hash(ticket);
        if (!_tickets.TryGetValue(key, out var entry))
        {
            return null;
        }

        genuine = true;

        // Used tickets stay until they expire, so a second use is recognized as genuine; only one redemption wins. The
        // expiry is checked after the ticket is marked, so a redemption that commits late cannot grant an expired one.
        if (entry.Used || !_tickets.TryUpdate(key, entry with { Used = true }, entry))
        {
            return null;
        }

        return entry.ExpiresAt > timeProvider.GetSteadyTime() ? entry.Grant : null;
    }

    /// <summary>Removes expired tickets.</summary>
    public void Purge()
    {
        var now = timeProvider.GetSteadyTime();
        foreach (var (key, entry) in _tickets)
        {
            if (entry.ExpiresAt <= now)
            {
                _tickets.TryRemove(key, out _);
            }
        }
    }

    private static string Hash(string ticket) => Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(ticket)));

    private static string Base64Url(byte[] bytes) => Convert.ToBase64String(bytes).TrimEnd('=').Replace('+', '-').Replace('/', '_');

    private sealed record Entry(ViewerTicketGrant Grant, DateTimeOffset ExpiresAt, bool Used = false);
}
