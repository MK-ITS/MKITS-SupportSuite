// SPDX-License-Identifier: AGPL-3.0-only
// Copyright (C) MK-ITSolutions and contributors

using System.Buffers.Binary;
using System.Data;
using System.Globalization;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using Microsoft.EntityFrameworkCore;
using MKITS.SupportSuite.Server.Infrastructure.Data;

namespace MKITS.SupportSuite.Server.Features.Audit;

/// <summary>Data for a new audit entry. <see cref="Details"/> must never contain secrets.</summary>
public sealed record AuditEntry(
    string EventType,
    AuditActorType ActorType,
    string? ActorId = null,
    string? Ip = null,
    string? TargetType = null,
    string? TargetId = null,
    IReadOnlyDictionary<string, string?>? Details = null);

/// <summary>Result of <see cref="IAuditLog.VerifyAsync"/>.</summary>
public sealed record AuditVerificationResult(bool IsValid, long CheckedEntries, long? FirstInvalidId);

/// <summary>Append-only, hash-chained audit log (docs/security-concept.md, threat T16).</summary>
public interface IAuditLog
{
    Task WriteAsync(AuditEntry entry, CancellationToken cancellationToken = default);

    /// <summary>Recomputes the hash chain and reports the first modified or missing entry.</summary>
    Task<AuditVerificationResult> VerifyAsync(CancellationToken cancellationToken = default);

    /// <summary>
    /// Deletes the entries older than <paramref name="cutoff"/> (retention) and records the deletion as a new entry
    /// (<see cref="AuditEventTypes.AuditPurged"/>) that names the hash the remaining chain starts from. Returns the
    /// number of deleted entries.
    /// </summary>
    Task<int> PurgeBeforeAsync(DateTimeOffset cutoff, CancellationToken cancellationToken = default);
}

/// <summary>
/// Writes audit entries in their own database context (never mixed with a request's pending changes)
/// and serializes writers so the hash chain stays linear.
/// </summary>
public sealed class AuditLog(IDbContextFactory<MkitsDbContext> dbFactory, TimeProvider timeProvider) : IAuditLog, IDisposable
{
    private const int HashSize = 32;
    private const string ThroughIdKey = "through_id";
    private const string ThroughHashKey = "through_hash";

    private static readonly JsonSerializerOptions DetailsJson = new() { WriteIndented = false };

    private readonly SemaphoreSlim _writeLock = new(1, 1);

    public async Task WriteAsync(AuditEntry entry, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(entry);

        await _writeLock.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            await WriteLockedAsync(entry, cancellationToken).ConfigureAwait(false);
        }
        finally
        {
            _writeLock.Release();
        }
    }

    public async Task<int> PurgeBeforeAsync(DateTimeOffset cutoff, CancellationToken cancellationToken = default)
    {
        await _writeLock.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            await using var db = await dbFactory.CreateDbContextAsync(cancellationToken).ConfigureAwait(false);

            // Only a prefix of the chain may go, so what is left still links up from the last deleted entry's hash. It ends
            // before the first entry to keep (in id order): if the clock went backwards, an older-looking entry after it is
            // kept too, never a newer one deleted. An entry from the future (written while the date was wrong) does not end
            // it, or nothing would be deleted until then; it goes together with the next entry that is really old.
            var now = timeProvider.GetUtcNow();
            var firstKept = await db.AuditEvents.AsNoTracking()
                .Where(e => e.Timestamp >= cutoff && e.Timestamp <= now)
                .OrderBy(e => e.Id)
                .Select(e => (long?)e.Id)
                .FirstOrDefaultAsync(cancellationToken).ConfigureAwait(false);
            var last = await db.AuditEvents.AsNoTracking()
                .Where(e => e.Timestamp < cutoff && (firstKept == null || e.Id < firstKept))
                .OrderByDescending(e => e.Id)
                .Select(e => new { e.Id, e.Hash })
                .FirstOrDefaultAsync(cancellationToken).ConfigureAwait(false);
            if (last is null)
            {
                return 0;
            }

            var count = await db.AuditEvents.CountAsync(e => e.Id <= last.Id, cancellationToken).ConfigureAwait(false);

            // The record first, then the deletion: if deleting fails, the chain is still whole and the next pass retries.
            await WriteLockedAsync(new AuditEntry(
                AuditEventTypes.AuditPurged, AuditActorType.System,
                Details: new Dictionary<string, string?>
                {
                    ["count"] = count.ToString(CultureInfo.InvariantCulture),
                    ["before"] = cutoff.ToString("O", CultureInfo.InvariantCulture),
                    [ThroughIdKey] = last.Id.ToString(CultureInfo.InvariantCulture),
                    [ThroughHashKey] = Convert.ToHexStringLower(last.Hash),
                }), cancellationToken).ConfigureAwait(false);
            return await db.AuditEvents.Where(e => e.Id <= last.Id).ExecuteDeleteAsync(cancellationToken).ConfigureAwait(false);
        }
        finally
        {
            _writeLock.Release();
        }
    }

    private async Task WriteLockedAsync(AuditEntry entry, CancellationToken cancellationToken)
    {
        await using var db = await dbFactory.CreateDbContextAsync(cancellationToken).ConfigureAwait(false);

        // Reading the last hash and appending happen in one write transaction that takes the write lock first (SQLite:
        // Serializable = BEGIN IMMEDIATE, waiting up to the busy timeout). The lock above only covers this process; the
        // recover-admin command (ADR-0038) writes from a second one, and two entries with the same predecessor would
        // break the chain.
        await using var transaction = await db.Database.BeginTransactionAsync(IsolationLevel.Serializable, cancellationToken).ConfigureAwait(false);
        var previousHash = await db.AuditEvents
            .OrderByDescending(e => e.Id)
            .Select(e => e.Hash)
            .FirstOrDefaultAsync(cancellationToken)
            .ConfigureAwait(false) ?? new byte[HashSize];

        var auditEvent = new AuditEvent
        {
            Timestamp = timeProvider.GetUtcNow(),
            ActorType = entry.ActorType,
            ActorId = entry.ActorId,
            Ip = entry.Ip,
            EventType = entry.EventType,
            TargetType = entry.TargetType,
            TargetId = entry.TargetId,
            Details = entry.Details is null
                ? "{}"
                : JsonSerializer.Serialize(new SortedDictionary<string, string?>(entry.Details.ToDictionary(), StringComparer.Ordinal), DetailsJson),
            PreviousHash = previousHash,
        };
        auditEvent.Hash = ComputeHash(auditEvent);

        db.AuditEvents.Add(auditEvent);
        await db.SaveChangesAsync(cancellationToken).ConfigureAwait(false);
        await transaction.CommitAsync(cancellationToken).ConfigureAwait(false);
    }

    public async Task<AuditVerificationResult> VerifyAsync(CancellationToken cancellationToken = default)
    {
        await using var db = await dbFactory.CreateDbContextAsync(cancellationToken).ConfigureAwait(false);

        // The chain starts at zero – or, after a retention purge, at the hash of the last deleted entry. That start is only
        // accepted if the newest purge entry (itself part of the chain, so checked below) names it: deleting old entries
        // without such a record is still detected.
        var expectedPrevious = new byte[HashSize];
        byte[]? purgeAnchor = null;
        var newestPurge = await db.AuditEvents.AsNoTracking()
            .Where(e => e.EventType == AuditEventTypes.AuditPurged)
            .OrderByDescending(e => e.Id)
            .Select(e => e.Details)
            .FirstOrDefaultAsync(cancellationToken).ConfigureAwait(false);
        if (newestPurge is not null)
        {
            purgeAnchor = PurgeAnchor(newestPurge);
        }

        long checkedEntries = 0;

        await foreach (var auditEvent in db.AuditEvents.AsNoTracking().OrderBy(e => e.Id).AsAsyncEnumerable()
                           .WithCancellation(cancellationToken).ConfigureAwait(false))
        {
            checkedEntries++;
            if (checkedEntries == 1 && purgeAnchor is not null && CryptographicOperations.FixedTimeEquals(auditEvent.PreviousHash, purgeAnchor))
            {
                expectedPrevious = purgeAnchor; // the oldest entry left after a purge
            }

            if (!CryptographicOperations.FixedTimeEquals(auditEvent.PreviousHash, expectedPrevious)
                || !CryptographicOperations.FixedTimeEquals(auditEvent.Hash, ComputeHash(auditEvent)))
            {
                return new AuditVerificationResult(false, checkedEntries, auditEvent.Id);
            }

            expectedPrevious = auditEvent.Hash;
        }

        return new AuditVerificationResult(true, checkedEntries, null);
    }

    public void Dispose() => _writeLock.Dispose();

    /// <summary>The hash a purge entry says the remaining chain starts from; <c>null</c> if it names none.</summary>
    private static byte[]? PurgeAnchor(string details)
    {
        try
        {
            using var json = JsonDocument.Parse(details);
            return json.RootElement.TryGetProperty(ThroughHashKey, out var hash) && hash.GetString() is { Length: HashSize * 2 } hex
                ? Convert.FromHexString(hex)
                : null;
        }
        catch (Exception ex) when (ex is JsonException or FormatException or InvalidOperationException)
        {
            return null;
        }
    }

    /// <summary>
    /// SHA-256 over the previous hash and all fields, each length-prefixed, so that no two different entries
    /// can produce the same input (no delimiter ambiguity).
    /// </summary>
    internal static byte[] ComputeHash(AuditEvent auditEvent)
    {
        using var buffer = new MemoryStream();

        buffer.Write(auditEvent.PreviousHash);
        WriteInt64(buffer, auditEvent.Timestamp.UtcTicks);
        WriteInt64(buffer, (long)auditEvent.ActorType);
        WriteString(buffer, auditEvent.ActorId);
        WriteString(buffer, auditEvent.Ip);
        WriteString(buffer, auditEvent.EventType);
        WriteString(buffer, auditEvent.TargetType);
        WriteString(buffer, auditEvent.TargetId);
        WriteString(buffer, auditEvent.Details);

        return SHA256.HashData(buffer.ToArray());
    }

    private static void WriteInt64(MemoryStream buffer, long value)
    {
        Span<byte> bytes = stackalloc byte[sizeof(long)];
        BinaryPrimitives.WriteInt64BigEndian(bytes, value);
        buffer.Write(bytes);
    }

    private static void WriteString(MemoryStream buffer, string? value)
    {
        if (value is null)
        {
            WriteInt64(buffer, -1);
            return;
        }

        var bytes = Encoding.UTF8.GetBytes(value);
        WriteInt64(buffer, bytes.Length);
        buffer.Write(bytes);
    }
}
