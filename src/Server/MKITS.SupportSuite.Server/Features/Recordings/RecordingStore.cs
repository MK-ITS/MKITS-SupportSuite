// SPDX-License-Identifier: AGPL-3.0-only
// Copyright (C) MK-ITSolutions and contributors

using System.Buffers.Binary;
using System.Collections.Concurrent;
using Google.Protobuf;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Options;
using MKITS.SupportSuite.Common.Protocol.V0;
using MKITS.SupportSuite.Server.Features.Audit;
using MKITS.SupportSuite.Server.Infrastructure.Configuration;
using MKITS.SupportSuite.Server.Infrastructure.Data;
using MKITS.SupportSuite.Server.Infrastructure.Storage;

namespace MKITS.SupportSuite.Server.Features.Recordings;

/// <summary>What happened to a recording chunk.</summary>
public enum RecordingAppendResult
{
    Stored,

    /// <summary>The recording reached its size limit or the data volume is low on space; the chunk was dropped.</summary>
    Truncated,

    /// <summary>Malformed, out of order or for an unknown key – a misbehaving agent.</summary>
    Rejected,
}

/// <summary>
/// Writes the encrypted chunks agents send (ADR-0031) to one file per recording – each chunk is the serialized
/// <c>RecordingData</c> after a 4-byte little-endian length – and keeps the database row. The server never decrypts
/// here; it only checks the framing: the first chunk is sequence 1 with a header for a key the server has, the
/// following ones strictly increase. A new sequence 1 (an agent that restarted) starts a new recording – the size limit
/// counts all recordings of a session together, and a session gets at most <see cref="MaxRecordingsPerSession"/>, so an
/// agent cannot get around the limit by restarting (security review F5). Below <c>Mkits:Storage:MinFreeMegabytes</c> of
/// free space a recording stops for good, so it cannot fill the volume the database needs.
/// </summary>
public sealed class RecordingStore(
    DataDirectory dataDirectory,
    IDbContextFactory<MkitsDbContext> dbFactory,
    IOptionsMonitor<RecordingOptions> options,
    RecordingKeyStore keys,
    IAuditLog auditLog,
    IDiskSpace diskSpace,
    TimeProvider timeProvider) : IAsyncDisposable
{
    /// <summary>Same as the largest frame (docs/protocol.md §1); a still image of a large screen fits.</summary>
    internal const int MaxChunkBytes = 1024 * 1024;

    /// <summary>Recordings one session may start (agent restarts); further restarts are rejected.</summary>
    internal const int MaxRecordingsPerSession = 8;

    private readonly ConcurrentDictionary<Guid, Writer> _writers = new();
    private readonly ConcurrentDictionary<Guid, SessionBudget> _budgets = new();

    /// <summary>Stores one chunk of the session's recording. Calls for one session must not overlap.</summary>
    public async Task<RecordingAppendResult> AppendAsync(Guid sessionId, RecordingData data, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(data);
        if (data.Ciphertext.Length is < 16 or > MaxChunkBytes)
        {
            return RecordingAppendResult.Rejected;
        }

        if (data.Sequence == 1)
        {
            if (!IsValidHeader(data.Header))
            {
                return RecordingAppendResult.Rejected;
            }

            var budget = _budgets.GetOrAdd(sessionId, _ => new SessionBudget());
            if (budget.Recordings >= MaxRecordingsPerSession)
            {
                return RecordingAppendResult.Rejected;
            }

            await CompleteAsync(sessionId, cancellationToken).ConfigureAwait(false);
            await StartAsync(sessionId, data.Header.KeyId, cancellationToken).ConfigureAwait(false);
            budget.Recordings++;
        }
        else if (data.Header is not null)
        {
            return RecordingAppendResult.Rejected; // the header belongs to the first chunk only
        }

        if (!_writers.TryGetValue(sessionId, out var writer) || data.Sequence <= writer.LastSequence)
        {
            return RecordingAppendResult.Rejected;
        }

        if (writer.Failed)
        {
            return RecordingAppendResult.Truncated; // the file may end in a partial chunk: nothing is appended after it
        }

        if (diskSpace.Check().IsLow)
        {
            // Stops for good, even if space comes back: the room left belongs to the database (logins, audit, sessions).
            writer.Failed = true;
            await MarkTruncatedAsync(writer, sessionId, "disk_space", cancellationToken).ConfigureAwait(false);
            return RecordingAppendResult.Truncated;
        }

        var bytes = data.ToByteArray();
        var used = _budgets.GetOrAdd(sessionId, _ => new SessionBudget());
        if (used.Bytes + 4 + bytes.Length > options.CurrentValue.MaxBytesPerSession)
        {
            await MarkTruncatedAsync(writer, sessionId, "size_limit", cancellationToken).ConfigureAwait(false);
            return RecordingAppendResult.Truncated;
        }

        var prefix = new byte[4];
        BinaryPrimitives.WriteInt32LittleEndian(prefix, bytes.Length);
        try
        {
            await writer.File.WriteAsync(prefix, cancellationToken).ConfigureAwait(false);
            await writer.File.WriteAsync(bytes, cancellationToken).ConfigureAwait(false);
            await writer.File.FlushAsync(cancellationToken).ConfigureAwait(false);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            // Disk full, read-only mount: the recording ends here (readers stop at a partial chunk), it is marked as truncated.
            writer.Failed = true;
            writer.Truncated = true;
            throw;
        }

        writer.Size += 4 + bytes.Length;
        used.Bytes += 4 + bytes.Length;
        writer.LastSequence = data.Sequence;
        return RecordingAppendResult.Stored;
    }

    /// <summary>The session ended (or its recording restarted): closes the file and records size and end.</summary>
    public async Task CompleteAsync(Guid sessionId, CancellationToken cancellationToken = default)
    {
        if (!_writers.TryRemove(sessionId, out var writer))
        {
            return;
        }

        await writer.File.DisposeAsync().ConfigureAwait(false);
        await using var db = await dbFactory.CreateDbContextAsync(cancellationToken).ConfigureAwait(false);
        await db.Recordings.Where(r => r.Id == writer.Id).ExecuteUpdateAsync(
            update => update
                .SetProperty(r => r.SizeBytes, writer.Size)
                .SetProperty(r => r.Truncated, writer.Truncated)
                .SetProperty(r => r.EndedAt, timeProvider.GetUtcNow()),
            cancellationToken).ConfigureAwait(false);
    }

    /// <summary>The session is over: closes its recording and forgets its budget.</summary>
    public async Task EndSessionAsync(Guid sessionId, CancellationToken cancellationToken = default)
    {
        try
        {
            await CompleteAsync(sessionId, cancellationToken).ConfigureAwait(false);
        }
        finally
        {
            _budgets.TryRemove(sessionId, out _);
        }
    }

    public async ValueTask DisposeAsync()
    {
        foreach (var sessionId in _writers.Keys.ToList())
        {
            await CompleteAsync(sessionId).ConfigureAwait(false);
        }
    }

    /// <summary>The size so far of a recording that is being written, or <c>null</c> if it is not (any more).</summary>
    public long? SizeWhileRunning(Recording recording)
    {
        ArgumentNullException.ThrowIfNull(recording);
        return _writers.TryGetValue(recording.SessionId, out var writer) && writer.Id == recording.Id ? writer.Size : null;
    }

    /// <summary>
    /// At the server's start, before agents connect: recordings a crash or power loss left open get the size and end their
    /// files show and are marked as truncated (the end is missing). Without this they would be listed as running, with no
    /// size, until their retention period is over. Returns their number.
    /// </summary>
    public async Task<int> CloseInterruptedAsync(CancellationToken cancellationToken = default)
    {
        await using var db = await dbFactory.CreateDbContextAsync(cancellationToken).ConfigureAwait(false);
        var interrupted = await db.Recordings.Where(r => r.EndedAt == null).ToListAsync(cancellationToken).ConfigureAwait(false);
        foreach (var recording in interrupted)
        {
            var (size, writtenAt) = FileFacts(PathOf(recording));
            recording.SizeBytes = size;
            recording.EndedAt = writtenAt is { } end && end > recording.CreatedAt ? end : recording.CreatedAt;
            recording.Truncated = true;
        }

        await db.SaveChangesAsync(cancellationToken).ConfigureAwait(false);
        return interrupted.Count;
    }

    private static (long Size, DateTimeOffset? WrittenAt) FileFacts(string path)
    {
        try
        {
            var file = new FileInfo(path);
            return file.Exists ? (file.Length, new DateTimeOffset(file.LastWriteTimeUtc, TimeSpan.Zero)) : (0, null);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            return (0, null); // a folder that cannot be read must not keep the server from starting
        }
    }

    internal string PathOf(Recording recording) => Path.Combine(dataDirectory.RecordingsPath, recording.FileName);

    /// <summary>Marks the recording as truncated; audited once per recording with the reason.</summary>
    private async Task MarkTruncatedAsync(Writer writer, Guid sessionId, string reason, CancellationToken cancellationToken)
    {
        if (writer.Truncated)
        {
            return;
        }

        writer.Truncated = true;
        await auditLog.WriteAsync(new AuditEntry(
            AuditEventTypes.RecordingTruncated, AuditActorType.System, TargetType: "recording", TargetId: writer.Id.ToString(),
            Details: new Dictionary<string, string?> { ["session"] = sessionId.ToString(), ["reason"] = reason }), cancellationToken).ConfigureAwait(false);
    }

    private bool IsValidHeader(RecordingHeader? header) =>
        header is not null
        && RecordingKeyStore.IsKeyId(header.KeyId)
        && header.KeyId == keys.Current().KeyId
        && header.AgentPublicKey.Length is > 0 and <= 200
        && header.Salt.Length == 32;

    /// <summary>
    /// Creates file and row and makes the recording the one the session writes to. It counts as running before its row can
    /// be seen, so an Admin or the retention can never delete it in between (<see cref="SizeWhileRunning"/>).
    /// </summary>
    private async Task StartAsync(Guid sessionId, string keyId, CancellationToken cancellationToken)
    {
        var now = timeProvider.GetUtcNow();
        var recording = new Recording
        {
            Id = Guid.CreateVersion7(),
            SessionId = sessionId,
            KeyId = keyId,
            CreatedAt = now,
            ExpiresAt = now.AddDays(options.CurrentValue.RetentionDays),
        };
        recording.FileName = recording.Id.ToString("N") + ".mkrec";

        Directory.CreateDirectory(dataDirectory.RecordingsPath);
        var fileOptions = new FileStreamOptions { Mode = FileMode.CreateNew, Access = FileAccess.Write, Options = FileOptions.Asynchronous };
        if (!OperatingSystem.IsWindows())
        {
            fileOptions.UnixCreateMode = UnixFileMode.UserRead | UnixFileMode.UserWrite;
        }

        var path = PathOf(recording);
        var file = new FileStream(path, fileOptions);
        _writers[sessionId] = new Writer(recording.Id, file);
        try
        {
            await using var db = await dbFactory.CreateDbContextAsync(cancellationToken).ConfigureAwait(false);
            db.Recordings.Add(recording);
            await db.SaveChangesAsync(cancellationToken).ConfigureAwait(false);
        }
        catch
        {
            _writers.TryRemove(sessionId, out _);
            await file.DisposeAsync().ConfigureAwait(false);
            DeleteUnlisted(path);
            throw;
        }

        await auditLog.WriteAsync(new AuditEntry(
            AuditEventTypes.RecordingStarted, AuditActorType.System, TargetType: "recording", TargetId: recording.Id.ToString(),
            Details: new Dictionary<string, string?> { ["session"] = sessionId.ToString(), ["key"] = keyId }), cancellationToken).ConfigureAwait(false);
    }

    /// <summary>
    /// Deletes recording files without a row once they are older than the retention period: left by a crash, or the
    /// database was restored without them. Nobody can play or delete them in the web UI, but they hold a customer's screen.
    /// Not earlier: the right database may still be restored.
    /// </summary>
    internal async Task<int> DeleteUnlistedAsync(CancellationToken cancellationToken)
    {
        var folder = new DirectoryInfo(dataDirectory.RecordingsPath);
        if (!folder.Exists)
        {
            return 0;
        }

        var limit = timeProvider.GetUtcNow().UtcDateTime.AddDays(-options.CurrentValue.RetentionDays);
        var old = folder.GetFiles("*.mkrec").Where(f => f.LastWriteTimeUtc < limit).ToList();
        if (old.Count == 0)
        {
            return 0;
        }

        await using var db = await dbFactory.CreateDbContextAsync(cancellationToken).ConfigureAwait(false);
        var listed = (await db.Recordings.AsNoTracking().Select(r => r.FileName).ToListAsync(cancellationToken).ConfigureAwait(false)).ToHashSet(StringComparer.Ordinal);
        var deleted = 0;
        foreach (var file in old.Where(f => !listed.Contains(f.Name)))
        {
            deleted += DeleteUnlisted(file.FullName) ? 1 : 0;
        }

        return deleted;
    }

    /// <summary>Removes the file of a recording that has no row.</summary>
    private static bool DeleteUnlisted(string path)
    {
        try
        {
            File.Delete(path);
            return true;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            return false; // tried again by the retention
        }
    }

    /// <summary>What a session used so far, over all its recordings (calls for one session do not overlap).</summary>
    private sealed class SessionBudget
    {
        public long Bytes { get; set; }

        public int Recordings { get; set; }
    }

    private sealed class Writer(Guid id, FileStream file)
    {
        public Guid Id { get; } = id;

        public FileStream File { get; } = file;

        public long Size { get; set; }

        public ulong LastSequence { get; set; }

        public bool Truncated { get; set; }

        /// <summary>Writing failed (disk full) or stopped to keep free space: nothing more is appended.</summary>
        public bool Failed { get; set; }
    }
}

/// <summary>
/// Deletes recordings after their retention period (hourly) and writes an audit entry for each. A recording whose file
/// cannot be deleted is kept and tried again next time; a failing pass is logged and does not stop the service.
/// </summary>
public sealed partial class RecordingRetention(
    IDbContextFactory<MkitsDbContext> dbFactory,
    RecordingStore store,
    IAuditLog auditLog,
    TimeProvider timeProvider,
    RetentionGuard guard,
    ILogger<RecordingRetention> logger) : BackgroundService
{
    private static readonly TimeSpan Interval = TimeSpan.FromHours(1);

    /// <summary>One pass; returns the number of deleted recordings.</summary>
    public async Task<int> DeleteExpiredAsync(CancellationToken cancellationToken)
    {
        if (!await guard.MayDeleteAsync(cancellationToken).ConfigureAwait(false))
        {
            return 0;
        }

        await using var db = await dbFactory.CreateDbContextAsync(cancellationToken).ConfigureAwait(false);
        var now = timeProvider.GetUtcNow();
        var expired = await db.Recordings.Where(r => r.ExpiresAt <= now).ToListAsync(cancellationToken).ConfigureAwait(false);
        var deleted = 0;
        foreach (var recording in expired)
        {
            if (store.SizeWhileRunning(recording) is not null)
            {
                continue; // still being written (a very long session, a short period): next time
            }

            try
            {
                File.Delete(store.PathOf(recording)); // no error if it is already gone
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                LogDeleteFailed(logger, ex, recording.Id);
                continue;
            }

            deleted++;
            db.Recordings.Remove(recording);
            await db.SaveChangesAsync(cancellationToken).ConfigureAwait(false);
            await auditLog.WriteAsync(new AuditEntry(
                AuditEventTypes.RecordingDeleted, AuditActorType.System, TargetType: "recording", TargetId: recording.Id.ToString(),
                Details: new Dictionary<string, string?> { ["session"] = recording.SessionId.ToString(), ["reason"] = "retention" }),
                cancellationToken).ConfigureAwait(false);
        }

        if (await store.DeleteUnlistedAsync(cancellationToken).ConfigureAwait(false) is > 0 and var unlisted)
        {
            LogUnlistedDeleted(logger, unlisted);
        }

        return deleted;
    }

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        using var timer = new PeriodicTimer(Interval, timeProvider);
        do
        {
            try
            {
                await DeleteExpiredAsync(stoppingToken).ConfigureAwait(false);
            }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                LogPassFailed(logger, ex); // e.g. the database is busy: next hour
            }
        }
        while (await timer.WaitForNextTickAsync(stoppingToken).ConfigureAwait(false));
    }

    [LoggerMessage(Level = LogLevel.Warning, Message = "Expired recording {RecordingId} could not be deleted; trying again later")]
    private static partial void LogDeleteFailed(ILogger logger, Exception exception, Guid recordingId);

    [LoggerMessage(Level = LogLevel.Information, Message = "Deleted {Count} old recording files that are not in the database")]
    private static partial void LogUnlistedDeleted(ILogger logger, int count);

    [LoggerMessage(Level = LogLevel.Error, Message = "Recording retention pass failed")]
    private static partial void LogPassFailed(ILogger logger, Exception exception);
}
