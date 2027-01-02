// SPDX-License-Identifier: AGPL-3.0-only
// Copyright (C) MK-ITSolutions and contributors

using System.Globalization;
using System.Text;

namespace MKITS.SupportSuite.Common.Files;

/// <summary>
/// Rules for files received over the file channel (docs/protocol.md §5, threat T14), shared by the agents and the
/// native viewer: the peer's name is sanitized, transfer ids are opaque tokens, and nothing is ever overwritten.
/// </summary>
public static class TransferFiles
{
    /// <summary>
    /// A file size for people: KB below a megabyte, MB below a gigabyte, GB above (binary units, at most one decimal),
    /// so the 4 GB limit reads "4 GB" and not "4096 MB".
    /// </summary>
    public static string FormatSize(long bytes, IFormatProvider? culture) => bytes switch
    {
        < 1024 * 1024 => string.Format(culture, "{0:0.#} KB", bytes / 1024d),
        < 1024 * 1024 * 1024 => string.Format(culture, "{0:0.#} MB", bytes / 1024d / 1024d),
        _ => string.Format(culture, "{0:0.#} GB", bytes / 1024d / 1024d / 1024d),
    };

    /// <summary>Largest chunk on the wire.</summary>
    public const int ChunkSize = 64 * 1024;

    /// <summary>Chunks on a slow link: one of <see cref="ChunkSize"/> alone would take half a second on 1 Mbit/s.</summary>
    public const int SmallChunkSize = 16 * 1024;

    /// <summary>
    /// Most bytes a sender has on the way before the receiver acknowledged them (<c>FileAck</c>): enough for full speed
    /// on ordinary links, far below the relay's 16 MiB queue limit at which it disconnects a slow peer. On a slow link it
    /// is less (<see cref="OutgoingTransfer"/>).
    /// </summary>
    public const long AckWindow = 2 * 1024 * 1024;

    /// <summary>A sender waits this long for the receiver's <c>FileDecision</c>; no answer counts as "no".</summary>
    public static readonly TimeSpan DecisionTimeout = TimeSpan.FromMinutes(2);

    /// <summary>
    /// A receiver stops asking its user this much earlier than <see cref="DecisionTimeout"/>, so that an answer given at
    /// the last moment still reaches a sender that is still waiting – otherwise network delay could turn a late "accept"
    /// into a transfer the sender gave up on (a partial file that never receives data and holds a slot).
    /// </summary>
    public static readonly TimeSpan QuestionTimeout = DecisionTimeout - TimeSpan.FromSeconds(10);

    /// <summary>
    /// How a file to send is opened: other programs may keep reading, writing and deleting it. A log file that an
    /// application still writes is a typical file to send, and opening with <see cref="FileShare.Read"/> failed on it
    /// (sharing violation). The sender reads exactly the size it announced, so a file that grows meanwhile is cut there.
    /// </summary>
    public const FileShare ReadShare = FileShare.ReadWrite | FileShare.Delete;

    /// <summary>A sender gives up (reason <c>timeout</c>) when no acknowledgment arrives for this long.</summary>
    public static readonly TimeSpan AckTimeout = TimeSpan.FromSeconds(60);

    /// <summary>
    /// After <c>FileComplete</c> a sender waits this long for <c>FileAck{saved}</c> (the receiver verified and stored the
    /// file) or a <c>FileCancel</c> (checksum, storage). No answer counts as sent: a receiver before protocol 0.8 never
    /// confirms.
    /// </summary>
    public static readonly TimeSpan SaveTimeout = TimeSpan.FromSeconds(30);

    /// <summary>Largest file accepted or offered.</summary>
    public const long MaxFileSize = 4L * 1024 * 1024 * 1024;

    /// <summary>Suffix of files that are still being received (renamed after the checksum matched).</summary>
    public const string PartSuffix = ".mkits-part";

    private static readonly HashSet<string> ReservedNames = new(StringComparer.OrdinalIgnoreCase)
    {
        "CON", "PRN", "AUX", "NUL",
        "COM1", "COM2", "COM3", "COM4", "COM5", "COM6", "COM7", "COM8", "COM9",
        "LPT1", "LPT2", "LPT3", "LPT4", "LPT5", "LPT6", "LPT7", "LPT8", "LPT9",
        "COM\u00B9", "COM\u00B2", "COM\u00B3", "LPT\u00B9", "LPT\u00B2", "LPT\u00B3", "CONIN$", "CONOUT$",
    };

    /// <summary>
    /// Longest file name in UTF-8. Linux allows 255 <b>bytes</b>, and a file being received has an id and
    /// <see cref="PartSuffix"/> behind its name: counted in characters, a name of 80 Chinese ones could not be stored.
    /// </summary>
    private const int MaxNameBytes = 200;

    private const int MaxExtensionBytes = 20;

    /// <summary>Why a file could not be stored, as sent to the other side: <c>disk_full</c> or <c>io</c>.</summary>
    public const string DiskFullReason = "disk_full";

    /// <summary>
    /// Opens the temporary file for a file to receive, with all the space it needs: a full disk shows at once and not
    /// after gigabytes, and without filling the disk of a running computer up to the last byte.
    /// </summary>
    /// <exception cref="IOException">The folder cannot be written, or the disk has too little space (<see cref="FailureReason"/>).</exception>
    public static FileStream CreatePart(string directory, string sanitizedName, long size)
    {
        Directory.CreateDirectory(directory);
        // The temporary name contains nothing from the peer except the sanitized file name.
        return new FileStream(Path.Combine(directory, $"{sanitizedName}.{Guid.NewGuid():N}{PartSuffix}"), new FileStreamOptions
        {
            Mode = FileMode.CreateNew,
            Access = FileAccess.Write,
            Share = FileShare.None,
            BufferSize = ChunkSize,
            Options = FileOptions.Asynchronous,
            PreallocationSize = size,
        });
    }

    /// <summary><see cref="DiskFullReason"/> if that is why <paramref name="error"/> happened, otherwise <c>io</c>.</summary>
    /// <param name="error">What creating or writing the file threw.</param>
    /// <param name="directory">The folder of the file.</param>
    /// <param name="missing">Bytes that still had to be stored.</param>
    public static string FailureReason(Exception error, string directory, long missing)
    {
        ArgumentNullException.ThrowIfNull(error);

        // ERROR_DISK_FULL and ERROR_HANDLE_DISK_FULL; ENOSPC and EDQUOT (a user's quota).
        var full = OperatingSystem.IsWindows()
            ? error.HResult is unchecked((int)0x80070070) or unchecked((int)0x80070027)
            : error.HResult is 28 or 122;
        if (!full && error is IOException)
        {
            // Reserving the space reports a full disk without a code.
            try
            {
                full = new DriveInfo(Path.GetFullPath(directory)).AvailableFreeSpace < missing;
            }
            catch (Exception ex) when (ex is ArgumentException or IOException or UnauthorizedAccessException)
            {
                // a network folder, or it is gone
            }
        }

        return full ? DiskFullReason : "io";
    }

    /// <summary>
    /// Marks a received file as coming from another computer, as browsers do (Windows only, "Mark of the Web"): Windows
    /// then asks before it starts such a program, and Office opens such a document in the protected view.
    /// </summary>
    public static void MarkAsFromInternet(string path)
    {
        if (!OperatingSystem.IsWindows())
        {
            return;
        }

        try
        {
            File.WriteAllText(path + ":Zone.Identifier", "[ZoneTransfer]\r\nZoneId=3\r\n");
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or NotSupportedException or ArgumentException)
        {
            // a file system without such marks (FAT, some network folders)
        }
    }

    /// <summary>
    /// Makes a received name safe: no directories, no characters invalid on Windows or Linux, no reserved device
    /// names, no trailing dots/spaces, at most 200 bytes in UTF-8. Never returns an empty name.
    /// </summary>
    public static string SanitizeFileName(string? name)
    {
        var candidate = (name ?? string.Empty).Replace('\\', '/');
        candidate = candidate[(candidate.LastIndexOf('/') + 1)..];

        var builder = new StringBuilder(candidate.Length);
        // By code point, so format characters outside the BMP (U+E0001…) are found too; a lone surrogate becomes U+FFFD.
        foreach (var rune in candidate.EnumerateRunes())
        {
            // Format characters include the bidirectional overrides: "invoice\u202Efdp.exe" would show as "invoiceexe.pdf".
            if (Rune.IsControl(rune) || Rune.GetUnicodeCategory(rune) == UnicodeCategory.Format
                || rune.Value is '<' or '>' or ':' or '"' or '|' or '?' or '*')
            {
                builder.Append('_');
            }
            else
            {
                builder.Append(rune.ToString());
            }
        }

        var result = builder.ToString().Trim().TrimEnd('.', ' ');
        if (Encoding.UTF8.GetByteCount(result) > MaxNameBytes)
        {
            var extension = Path.GetExtension(result);
            var extensionBytes = Encoding.UTF8.GetByteCount(extension);
            result = extensionBytes is > 0 and <= MaxExtensionBytes
                ? Shorten(result[..^extension.Length], MaxNameBytes - extensionBytes) + extension
                : Shorten(result, MaxNameBytes);
        }

        if (result.Length == 0 || result.All(c => c == '.'))
        {
            return "file";
        }

        var stem = result.Split('.')[0].TrimEnd(' '); // "CON .txt" is the device, too
        return ReservedNames.Contains(stem) ? "_" + result : result;
    }

    /// <summary>The first characters that fit into <paramref name="maxBytes"/>; never half a character, no space or dot at the end.</summary>
    private static string Shorten(string text, int maxBytes)
    {
        var bytes = 0;
        var length = 0;
        foreach (var rune in text.EnumerateRunes())
        {
            bytes += rune.Utf8SequenceLength;
            if (bytes > maxBytes)
            {
                break;
            }

            length += rune.Utf16SequenceLength;
        }

        return text[..length].TrimEnd('.', ' ');
    }

    /// <summary>Transfer ids are opaque tokens: 1–64 letters, digits, '-' or '_'.</summary>
    public static bool IsValidTransferId(string? transferId) =>
        !string.IsNullOrEmpty(transferId) && transferId.Length <= 64 && transferId.All(c => char.IsAsciiLetterOrDigit(c) || c is '-' or '_');

    /// <summary><c>name.ext</c>, then <c>name (1).ext</c>, <c>name (2).ext</c>, … – never overwrites.</summary>
    public static string UniquePath(string directory, string fileName)
    {
        var path = Path.Combine(directory, fileName);
        var stem = Path.GetFileNameWithoutExtension(fileName);
        var extension = Path.GetExtension(fileName);
        // A folder of the same name counts as taken too: moving the file onto it would fail and lose the transfer.
        for (var i = 1; (File.Exists(path) || Directory.Exists(path)) && i < 10_000; i++)
        {
            path = Path.Combine(directory, $"{stem} ({i}){extension}");
        }

        return path;
    }
}
