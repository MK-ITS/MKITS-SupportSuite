// SPDX-License-Identifier: AGPL-3.0-only
// Copyright (C) MK-ITSolutions and contributors

using System.Globalization;
using System.Text;

namespace MKITS.SupportSuite.Common.Text;

/// <summary>Cleans text that another party reports – a machine name, an OS name – before it is stored and shown.</summary>
public static class DisplayText
{
    /// <summary>
    /// Without control and format characters (line breaks in an e-mail subject, bidirectional overrides that make
    /// "evil\u202Elpmaxe" look like "evilexample"), trimmed and cut to <paramref name="maxLength"/> UTF-16 units without
    /// splitting a character. <c>null</c> if nothing is left.
    /// </summary>
    public static string? Clean(string? value, int maxLength)
    {
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(maxLength);
        if (string.IsNullOrWhiteSpace(value))
        {
            return null;
        }

        var builder = new StringBuilder(value.Length);
        foreach (var rune in value.EnumerateRunes()) // by code point: format characters outside the BMP too
        {
            if (Rune.IsControl(rune) || Rune.GetUnicodeCategory(rune) == UnicodeCategory.Format)
            {
                builder.Append(' ');
                continue;
            }

            if (builder.Length + rune.Utf16SequenceLength > maxLength + 64)
            {
                break; // enough to fill maxLength after trimming
            }

            builder.Append(rune.ToString());
        }

        var cleaned = builder.ToString().Trim();
        if (cleaned.Length > maxLength)
        {
            var cut = char.IsHighSurrogate(cleaned[maxLength - 1]) ? maxLength - 1 : maxLength;
            cleaned = cleaned[..cut].TrimEnd();
        }

        return cleaned.Length == 0 ? null : cleaned;
    }
}
