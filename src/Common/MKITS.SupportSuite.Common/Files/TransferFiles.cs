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

    /// <summary>
    /// Most bytes a sender has on the way before the receiver acknowledged them (<c>FileAck</c>): enough for full speed
    /// on ordinary links, far below the relay's 16 MiB queue limit at which it disconnects a slow peer.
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
    };

    /// <summary>
    /// Makes a received name safe: no directories, no characters invalid on Windows or Linux, no reserved device
    /// names, no trailing dots/spaces, at most 200 characters. Never returns an empty name.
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
        if (result.Length > 200)
        {
            var extension = Path.GetExtension(result);
            result = extension.Length is > 0 and <= 20 ? result[..(200 - extension.Length)] + extension : result[..200];
        }

        if (result.Length == 0 || result.All(c => c == '.'))
        {
            return "file";
        }

        var stem = result.Split('.')[0];
        return ReservedNames.Contains(stem) ? "_" + result : result;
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
