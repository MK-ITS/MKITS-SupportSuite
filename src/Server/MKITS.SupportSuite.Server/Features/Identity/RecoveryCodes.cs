// SPDX-License-Identifier: AGPL-3.0-only
// Copyright (C) MK-ITSolutions and contributors

namespace MKITS.SupportSuite.Server.Features.Identity;

/// <summary>Reads recovery codes as people type them.</summary>
public static class RecoveryCodes
{
    private const int GroupLength = 5;

    /// <summary>
    /// The code as it was issued (<c>XXXXX-XXXXX</c>, upper case). Identity compares it character by character: typed from
    /// paper in lower case or without the hyphen, a genuine code was refused – and counted towards the lockout and the
    /// IP ban, for someone who has already lost the authenticator.
    /// </summary>
    public static string Normalize(string? typed)
    {
        var characters = string.Concat((typed ?? string.Empty).Where(char.IsAsciiLetterOrDigit)).ToUpperInvariant();
        return characters.Length == 2 * GroupLength
            ? $"{characters[..GroupLength]}-{characters[GroupLength..]}"
            : characters;
    }
}
