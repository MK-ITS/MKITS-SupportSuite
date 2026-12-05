// SPDX-License-Identifier: AGPL-3.0-only
// Copyright (C) MK-ITSolutions and contributors

using System.Globalization;
using System.Security.Claims;
using System.Text;
using MKITS.SupportSuite.Server.Features.Identity;

namespace MKITS.SupportSuite.Server.Features.Audit;

/// <summary>HTTP endpoints of the audit log: CSV export for Admins.</summary>
public static class AuditEndpoints
{
    public const string ExportPath = "/admin/audit/export.csv";

    /// <summary>Longer search texts are refused (the page's input has the same limit).</summary>
    public const int MaxFilterLength = 200;

    public static IEndpointRouteBuilder MapAuditEndpoints(this IEndpointRouteBuilder endpoints)
    {
        ArgumentNullException.ThrowIfNull(endpoints);

        // GET with the filters in the query string: they are not secret, and a plain link downloads the file.
        endpoints.MapGet(ExportPath, ExportAsync).RequireAuthorization(Policies.Admin);
        return endpoints;
    }

    private static async Task ExportAsync(
        HttpContext context,
        string? type,
        string? text,
        AuditLogReader reader,
        IAuditLog auditLog,
        UserAdministration users,
        TimeProvider timeProvider)
    {
        if (type?.Length > MaxFilterLength || text?.Length > MaxFilterLength)
        {
            context.Response.StatusCode = StatusCodes.Status400BadRequest;
            return;
        }

        var cancellationToken = context.RequestAborted;

        // Exports leave the tamper-evident log, so they are audited themselves (before the data, so the file shows it).
        await auditLog.WriteAsync(
            new AuditEntry(
                AuditEventTypes.AuditExported,
                AuditActorType.User,
                ActorId: context.User.FindFirstValue(ClaimTypes.NameIdentifier),
                Ip: context.Connection.RemoteIpAddress?.ToString(),
                Details: new Dictionary<string, string?> { ["type"] = type, ["text"] = text }),
            cancellationToken).ConfigureAwait(false);

        var names = (await users.ListAsync(cancellationToken).ConfigureAwait(false))
            .ToDictionary(u => u.Id.ToString(), u => u.UserName, StringComparer.Ordinal);

        var fileName = $"mkits-audit-{timeProvider.GetUtcNow().ToString("yyyyMMdd-HHmmss", CultureInfo.InvariantCulture)}.csv";
        context.Response.ContentType = "text/csv; charset=utf-8";
        context.Response.Headers.CacheControl = "no-store";
        context.Response.Headers.ContentDisposition = $"attachment; filename=\"{fileName}\"";

        // UTF-8 with BOM: spreadsheet applications detect the encoding (umlauts in names) only with it.
        var writer = new StreamWriter(context.Response.Body, new UTF8Encoding(encoderShouldEmitUTF8Identifier: true), 16 * 1024, leaveOpen: true);
        await using (writer.ConfigureAwait(false))
        {
            await AuditCsv.WriteAsync(
                writer,
                reader.ExportAsync(new AuditQuery(type, text), cancellationToken),
                id => names.GetValueOrDefault(id),
                cancellationToken).ConfigureAwait(false);
            await writer.FlushAsync(cancellationToken).ConfigureAwait(false);
        }
    }
}
