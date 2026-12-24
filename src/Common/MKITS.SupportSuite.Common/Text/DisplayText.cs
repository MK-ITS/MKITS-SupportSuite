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

        // Only the kept text counts towards the limit: leading white space and removed characters are skipped, and a
        // hostile input of any length costs at most maxLength + 2 units of memory.
        var builder = new StringBuilder(Math.Min(value.Length, maxLength + 2));
        foreach (var rune in value.EnumerateRunes()) // by code point: format characters outside the BMP too
        {
            var kept = Rune.IsControl(rune) || Rune.GetUnicodeCategory(rune) == UnicodeCategory.Format ? new Rune(' ') : rune;
            if (builder.Length == 0 && Rune.IsWhiteSpace(kept))
            {
                continue;
            }

            builder.Append(kept.ToString());
            if (builder.Length > maxLength)
            {
                break; // more than fits: cut below
            }
        }

        if (builder.Length > maxLength)
        {
            builder.Length = char.IsHighSurrogate(builder[maxLength - 1]) ? maxLength - 1 : maxLength;
        }

        var cleaned = builder.ToString().TrimEnd();
        return cleaned.Length == 0 ? null : cleaned;
    }
}
