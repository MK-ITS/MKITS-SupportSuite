// SPDX-License-Identifier: AGPL-3.0-only
// Copyright (C) MK-ITSolutions and contributors

using System.Runtime.CompilerServices;
using Microsoft.EntityFrameworkCore;
using MKITS.SupportSuite.Server.Infrastructure.Data;

namespace MKITS.SupportSuite.Server.Features.Audit;

/// <summary>Filter for the audit log view. All criteria are optional and combined with AND.</summary>
public sealed record AuditQuery(string? EventTypePrefix = null, string? Text = null, int Page = 1, int PageSize = 50);

/// <summary>One page of audit entries plus the total number of matches.</summary>
public sealed record AuditPage(IReadOnlyList<AuditEvent> Items, int TotalCount, int Page, int PageSize)
{
    public int PageCount => Math.Max(1, (TotalCount + PageSize - 1) / PageSize);
}

/// <summary>Read access to the audit log for the admin UI (newest first).</summary>
public sealed class AuditLogReader(IDbContextFactory<MkitsDbContext> dbFactory)
{
    public const int MaxPageSize = 200;

    private const string LikeEscape = "\\";

    public async Task<AuditPage> QueryAsync(AuditQuery query, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(query);

        var pageSize = Math.Clamp(query.PageSize, 1, MaxPageSize);
        var page = Math.Max(1, query.Page);

        await using var db = await dbFactory.CreateDbContextAsync(cancellationToken).ConfigureAwait(false);
        var events = await FilterAsync(db, query, cancellationToken).ConfigureAwait(false);

        var total = await events.CountAsync(cancellationToken).ConfigureAwait(false);
        var items = await events
            .OrderByDescending(e => e.Id)
            .Skip((page - 1) * pageSize)
            .Take(pageSize)
            .ToListAsync(cancellationToken).ConfigureAwait(false);

        return new AuditPage(items, total, page, pageSize);
    }

    /// <summary>All matching entries for the export, oldest first (the order of the hash chain), streamed.</summary>
    public async IAsyncEnumerable<AuditEvent> ExportAsync(
        AuditQuery query,
        [EnumeratorCancellation] CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(query);

        var db = await dbFactory.CreateDbContextAsync(cancellationToken).ConfigureAwait(false);
        await using (db.ConfigureAwait(false))
        {
            var filtered = await FilterAsync(db, query, cancellationToken).ConfigureAwait(false);
            var events = filtered.OrderBy(e => e.Id).AsAsyncEnumerable();
            await foreach (var entry in events.WithCancellation(cancellationToken).ConfigureAwait(false))
            {
                yield return entry;
            }
        }
    }

    /// <summary>
    /// Names of the current users, devices and device groups by id, as the log stores ids only. What was deleted since
    /// has no name any more.
    /// </summary>
    public async Task<IReadOnlyDictionary<string, string>> NamesAsync(CancellationToken cancellationToken = default)
    {
        await using var db = await dbFactory.CreateDbContextAsync(cancellationToken).ConfigureAwait(false);
        var users = await db.Users.AsNoTracking().Select(u => new { u.Id, Name = u.UserName }).ToListAsync(cancellationToken).ConfigureAwait(false);
        var devices = await db.Devices.AsNoTracking().Select(d => new { d.Id, Name = (string?)d.Name }).ToListAsync(cancellationToken).ConfigureAwait(false);
        var groups = await db.DeviceGroups.AsNoTracking().Select(g => new { g.Id, Name = (string?)g.Name }).ToListAsync(cancellationToken).ConfigureAwait(false);
        return users.Concat(devices).Concat(groups)
            .Where(entry => !string.IsNullOrEmpty(entry.Name))
            .ToDictionary(entry => entry.Id.ToString(), entry => entry.Name!, StringComparer.Ordinal);
    }

    private static async Task<IQueryable<AuditEvent>> FilterAsync(MkitsDbContext db, AuditQuery query, CancellationToken cancellationToken)
    {
        var events = db.AuditEvents.AsNoTracking();
        if (!string.IsNullOrWhiteSpace(query.EventTypePrefix))
        {
            var prefix = EscapeLike(query.EventTypePrefix.Trim()) + "%";
            events = events.Where(e => EF.Functions.Like(e.EventType, prefix, LikeEscape));
        }

        if (!string.IsNullOrWhiteSpace(query.Text))
        {
            var pattern = "%" + EscapeLike(query.Text.Trim()) + "%";

            // The page shows names, the log stores ids: search for the ids of the users, devices and groups found by name.
            var ids = (await db.Users.Where(u => EF.Functions.Like(u.UserName, pattern, LikeEscape)).Select(u => u.Id)
                    .Union(db.Devices.Where(d => EF.Functions.Like(d.Name, pattern, LikeEscape)).Select(d => d.Id))
                    .Union(db.DeviceGroups.Where(g => EF.Functions.Like(g.Name, pattern, LikeEscape)).Select(g => g.Id))
                    .ToListAsync(cancellationToken).ConfigureAwait(false))
                .ConvertAll(id => id.ToString());
            events = events.Where(e =>
                ids.Contains(e.ActorId!) || ids.Contains(e.TargetId!) ||
                EF.Functions.Like(e.Ip, pattern, LikeEscape) ||
                EF.Functions.Like(e.ActorId, pattern, LikeEscape) ||
                EF.Functions.Like(e.TargetId, pattern, LikeEscape) ||
                EF.Functions.Like(e.Details, pattern, LikeEscape));
        }

        return events;
    }

    /// <summary>User input is matched literally: LIKE wildcards (% _) and the escape character are escaped.</summary>
    internal static string EscapeLike(string value) =>
        value.Replace("\\", "\\\\", StringComparison.Ordinal)
            .Replace("%", "\\%", StringComparison.Ordinal)
            .Replace("_", "\\_", StringComparison.Ordinal);
}
