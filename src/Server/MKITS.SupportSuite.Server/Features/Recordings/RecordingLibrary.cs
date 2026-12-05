// SPDX-License-Identifier: AGPL-3.0-only
// Copyright (C) MK-ITSolutions and contributors

using System.Buffers.Binary;
using Google.Protobuf;
using Microsoft.EntityFrameworkCore;
using MKITS.SupportSuite.Common.Crypto;
using MKITS.SupportSuite.Common.Protocol.V0;
using MKITS.SupportSuite.Server.Features.Audit;
using MKITS.SupportSuite.Server.Infrastructure.Data;

namespace MKITS.SupportSuite.Server.Features.Recordings;

/// <summary>One thing in a recording's timeline; stills point to their chunk in the file instead of holding the image.</summary>
public sealed record TimelineItem(long OffsetMs, RecordingEntry.BodyOneofCase Kind, string? Who, string? Text, long? StillPosition, int Width = 0, int Height = 0);

/// <summary>
/// Admins' access to recordings (ADR-0031): list, timeline, still images, deletion. The server decrypts here with its
/// recording key; every look at a recording and every deletion is audited.
/// </summary>
public sealed class RecordingLibrary(
    IDbContextFactory<MkitsDbContext> dbFactory,
    RecordingStore store,
    RecordingKeyStore keys,
    IAuditLog auditLog)
{
    public async Task<IReadOnlyList<Recording>> ListAsync(CancellationToken cancellationToken = default)
    {
        await using var db = await dbFactory.CreateDbContextAsync(cancellationToken).ConfigureAwait(false);
        var recordings = await db.Recordings.AsNoTracking().ToListAsync(cancellationToken).ConfigureAwait(false);
        return recordings.OrderByDescending(r => r.CreatedAt).ToList(); // ordered in memory: DateTimeOffset is a converted column
    }

    public async Task<Recording?> FindAsync(Guid id, CancellationToken cancellationToken = default)
    {
        await using var db = await dbFactory.CreateDbContextAsync(cancellationToken).ConfigureAwait(false);
        return await db.Recordings.AsNoTracking().SingleOrDefaultAsync(r => r.Id == id, cancellationToken).ConfigureAwait(false);
    }

    /// <summary>
    /// Decrypts the recording and returns its timeline (no images); audited as <c>recording.viewed</c>. <c>null</c> if
    /// the recording, its file or its key is missing. Chunks that do not decrypt are skipped.
    /// </summary>
    public async Task<IReadOnlyList<TimelineItem>?> ReadTimelineAsync(Guid id, Guid actorUserId, string? ip, CancellationToken cancellationToken = default)
    {
        if (await FindAsync(id, cancellationToken).ConfigureAwait(false) is not { } recording || !File.Exists(store.PathOf(recording)))
        {
            return null;
        }

        await auditLog.WriteAsync(new AuditEntry(
            AuditEventTypes.RecordingViewed, AuditActorType.User, actorUserId.ToString(), ip, "recording", id.ToString(),
            new Dictionary<string, string?> { ["session"] = recording.SessionId.ToString() }), cancellationToken).ConfigureAwait(false);

        var items = new List<TimelineItem>();
        if (TryOpenRead(recording) is not { } file)
        {
            return null;
        }

        await using (file.ConfigureAwait(false))
        {
            RecordingOpener? opener = null;
            try
            {
                while (await ReadChunkAsync(file, cancellationToken).ConfigureAwait(false) is { } chunk)
                {
                    opener ??= Open(recording, chunk.Data);
                    if (opener is null)
                    {
                        return null;
                    }

                    if (opener.Open(chunk.Data.Sequence, chunk.Data.Ciphertext.Span) is { } plaintext && Parse(plaintext) is { } entry)
                    {
                        items.Add(ToItem(entry, chunk.Position));
                    }
                }
            }
            finally
            {
                opener?.Dispose();
            }
        }

        return items;
    }

    /// <summary>The JPEG of the still whose chunk starts at <paramref name="position"/>, or <c>null</c>.</summary>
    public async Task<byte[]?> ReadStillAsync(Guid id, long position, CancellationToken cancellationToken = default)
    {
        if (position < 0 || await FindAsync(id, cancellationToken).ConfigureAwait(false) is not { } recording || !File.Exists(store.PathOf(recording)))
        {
            return null;
        }

        if (TryOpenRead(recording) is not { } file)
        {
            return null;
        }

        await using (file.ConfigureAwait(false))
        {
            if (await ReadChunkAsync(file, cancellationToken).ConfigureAwait(false) is not { } first)
            {
                return null;
            }

            // Only a position where a chunk really starts decrypts: anything else fails authentication.
            file.Position = position;
            if (await ReadChunkAsync(file, cancellationToken).ConfigureAwait(false) is not { } chunk)
            {
                return null;
            }

            using var opener = Open(recording, first.Data);
            return opener?.Open(chunk.Data.Sequence, chunk.Data.Ciphertext.Span) is { } plaintext
                && Parse(plaintext) is { BodyCase: RecordingEntry.BodyOneofCase.Screen } entry
                ? entry.Screen.Jpeg.ToByteArray()
                : null;
        }
    }

    /// <summary>
    /// Deletes file and row; audited as <c>recording.deleted</c> with the Admin's address. <c>false</c> if it did not
    /// exist or its file cannot be deleted right now (the row is kept then).
    /// </summary>
    public async Task<bool> DeleteAsync(Guid id, Guid actorUserId, string? ip = null, CancellationToken cancellationToken = default)
    {
        await using var db = await dbFactory.CreateDbContextAsync(cancellationToken).ConfigureAwait(false);
        if (await db.Recordings.SingleOrDefaultAsync(r => r.Id == id, cancellationToken).ConfigureAwait(false) is not { } recording)
        {
            return false;
        }

        await store.CompleteAsync(recording.SessionId, cancellationToken).ConfigureAwait(false); // still being written
        try
        {
            File.Delete(store.PathOf(recording));
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            return false;
        }

        db.Recordings.Remove(recording);
        await db.SaveChangesAsync(cancellationToken).ConfigureAwait(false);
        await auditLog.WriteAsync(new AuditEntry(
            AuditEventTypes.RecordingDeleted, AuditActorType.User, actorUserId.ToString(), ip, "recording", id.ToString(),
            Details: new Dictionary<string, string?> { ["session"] = recording.SessionId.ToString(), ["reason"] = "manual" }),
            cancellationToken).ConfigureAwait(false);
        return true;
    }

    /// <summary>
    /// The next chunk (length-prefixed <c>RecordingData</c>) and where it started, or <c>null</c> at the end or at a
    /// malformed chunk (e.g. cut off by a crash while writing).
    /// </summary>
    internal static async Task<(long Position, RecordingData Data)?> ReadChunkAsync(Stream file, CancellationToken cancellationToken)
    {
        var position = file.Position;
        var prefix = new byte[4];
        if (await file.ReadAtLeastAsync(prefix, 4, throwOnEndOfStream: false, cancellationToken).ConfigureAwait(false) < 4)
        {
            return null;
        }

        var length = BinaryPrimitives.ReadInt32LittleEndian(prefix);
        if (length <= 0 || length > RecordingStore.MaxChunkBytes + 4096 || length > file.Length - file.Position)
        {
            return null;
        }

        var buffer = new byte[length];
        await file.ReadExactlyAsync(buffer, cancellationToken).ConfigureAwait(false);
        try
        {
            return (position, RecordingData.Parser.ParseFrom(buffer));
        }
        catch (InvalidProtocolBufferException)
        {
            return null;
        }
    }

    private static RecordingEntry? Parse(byte[] plaintext)
    {
        try
        {
            return RecordingEntry.Parser.ParseFrom(plaintext);
        }
        catch (InvalidProtocolBufferException)
        {
            return null;
        }
    }

    private static TimelineItem ToItem(RecordingEntry entry, long position) => entry.BodyCase switch
    {
        RecordingEntry.BodyOneofCase.Screen => new TimelineItem((long)entry.OffsetMs, entry.BodyCase, null, null, position, (int)entry.Screen.Width, (int)entry.Screen.Height),
        RecordingEntry.BodyOneofCase.Chat => new TimelineItem((long)entry.OffsetMs, entry.BodyCase, entry.Chat.Author, entry.Chat.Text, null),
        RecordingEntry.BodyOneofCase.File => new TimelineItem(
            (long)entry.OffsetMs, entry.BodyCase, entry.File.ToCustomer ? entry.File.Supporter : null, $"{entry.File.Name} ({entry.File.Size} B)", null),
        RecordingEntry.BodyOneofCase.Event => new TimelineItem((long)entry.OffsetMs, entry.BodyCase, entry.Event.Detail, entry.Event.Kind, null),
        _ => new TimelineItem((long)entry.OffsetMs, entry.BodyCase, null, null, null),
    };

    /// <summary>The recording's file, or <c>null</c> if it is gone or cannot be opened right now.</summary>
    private FileStream? TryOpenRead(Recording recording)
    {
        try
        {
            return new FileStream(
                store.PathOf(recording),
                new FileStreamOptions { Mode = FileMode.Open, Access = FileAccess.Read, Share = FileShare.ReadWrite | FileShare.Delete, Options = FileOptions.Asynchronous });
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            return null;
        }
    }

    private RecordingOpener? Open(Recording recording, RecordingData first)
    {
        if (first.Header is null || first.Header.KeyId != recording.KeyId)
        {
            return null;
        }

        using var key = keys.Find(recording.KeyId);
        if (key is null)
        {
            return null;
        }

        try
        {
            return RecordingCrypto.Open(recording.SessionId.ToString(), first.Header, key);
        }
        catch (System.Security.Cryptography.CryptographicException)
        {
            return null;
        }
    }
}
