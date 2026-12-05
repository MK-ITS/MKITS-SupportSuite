// SPDX-License-Identifier: AGPL-3.0-only
// Copyright (C) MK-ITSolutions and contributors

using System.Globalization;

namespace MKITS.SupportSuite.Server.Features.Audit;

/// <summary>
/// CSV form of the audit log (RFC 4180, CRLF line ends). Columns are stable – external tools may rely on them; the
/// hashes allow checking the chain outside the server.
/// </summary>
public static class AuditCsv
{
    public const string Header =
        "id,timestamp_utc,event_type,actor_type,actor_id,actor_name,ip,target_type,target_id,details,previous_hash,hash";

    /// <summary>
    /// Writes the header and one line per event, in the order of <paramref name="events"/>; <paramref name="userName"/>
    /// resolves user ids to user names (null if unknown) for the actor_name column.
    /// </summary>
    public static async Task WriteAsync(
        TextWriter writer,
        IAsyncEnumerable<AuditEvent> events,
        Func<string, string?> userName,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(writer);
        ArgumentNullException.ThrowIfNull(events);
        ArgumentNullException.ThrowIfNull(userName);

        await writer.WriteAsync(Header + "\r\n").ConfigureAwait(false);
        await foreach (var entry in events.WithCancellation(cancellationToken).ConfigureAwait(false))
        {
            await writer.WriteAsync(Line(entry, userName)).ConfigureAwait(false);
        }
    }

    internal static string Line(AuditEvent entry, Func<string, string?> userName)
    {
        string?[] fields =
        [
            entry.Id.ToString(CultureInfo.InvariantCulture),
            entry.Timestamp.UtcDateTime.ToString("yyyy-MM-dd'T'HH:mm:ss.fff'Z'", CultureInfo.InvariantCulture),
            entry.EventType,
            entry.ActorType.ToString(),
            entry.ActorId,
            entry.ActorType == AuditActorType.User && entry.ActorId is { } id ? userName(id) : null,
            entry.Ip,
            entry.TargetType,
            entry.TargetId,
            entry.Details == "{}" ? null : entry.Details,
            Convert.ToHexStringLower(entry.PreviousHash),
            Convert.ToHexStringLower(entry.Hash),
        ];
        return string.Join(',', fields.Select(Field)) + "\r\n";
    }

    /// <summary>
    /// One field: quoted if needed. Values that a spreadsheet would run as a formula get a leading apostrophe – a
    /// leading tab or CR, or = + - @ as the first character after leading white space (spreadsheets skip it). User
    /// names, IPs and details come from outside (OWASP "CSV injection").
    /// </summary>
    internal static string Field(string? value)
    {
        if (string.IsNullOrEmpty(value))
        {
            return string.Empty;
        }

        var start = value.AsSpan().TrimStart();
        if (value[0] is '\t' or '\r' || (!start.IsEmpty && start[0] is '=' or '+' or '-' or '@'))
        {
            value = "'" + value;
        }

        return value.AsSpan().IndexOfAny(",\"\r\n") >= 0
            ? "\"" + value.Replace("\"", "\"\"", StringComparison.Ordinal) + "\""
            : value;
    }
}
