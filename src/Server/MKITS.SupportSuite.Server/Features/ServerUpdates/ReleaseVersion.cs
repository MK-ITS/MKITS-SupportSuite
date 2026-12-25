// SPDX-License-Identifier: AGPL-3.0-only
// Copyright (C) MK-ITSolutions and contributors

using System.Globalization;

namespace MKITS.SupportSuite.Server.Features.ServerUpdates;

/// <summary>A semantic version (<c>v1.2.3</c>, <c>1.2.3-rc.1+abc</c>), ordered by the SemVer 2.0 precedence rules.</summary>
public sealed record ReleaseVersion(int Major, int Minor, int Patch, IReadOnlyList<string> PreRelease)
{
    /// <summary>
    /// Parses a version or tag (an optional leading <c>v</c>) by the SemVer 2.0 grammar: no leading zeroes, identifiers of
    /// ASCII letters, digits and hyphens, valid build metadata (ignored for the order), nothing around it. <c>null</c> if
    /// it is none – a tag from the internet is taken only if it is exactly a version.
    /// </summary>
    public static ReleaseVersion? Parse(string? value)
    {
        var text = value ?? string.Empty;
        if (text.StartsWith('v') || text.StartsWith('V'))
        {
            text = text[1..];
        }

        var plus = text.IndexOf('+', StringComparison.Ordinal);
        if (plus >= 0)
        {
            if (!text[(plus + 1)..].Split('.').All(IsIdentifier))
            {
                return null;
            }

            text = text[..plus];
        }

        var dash = text.IndexOf('-', StringComparison.Ordinal);
        var core = (dash >= 0 ? text[..dash] : text).Split('.');
        var preRelease = dash >= 0 ? text[(dash + 1)..].Split('.') : [];
        if (core.Length != 3 || !preRelease.All(p => IsIdentifier(p) && !HasLeadingZero(p))
            || !TryCoreNumber(core[0], out var major) || !TryCoreNumber(core[1], out var minor) || !TryCoreNumber(core[2], out var patch))
        {
            return null;
        }

        return new ReleaseVersion(major, minor, patch, preRelease);
    }

    public bool IsPreRelease => PreRelease.Count > 0;

    /// <summary>Whether this version comes after <paramref name="other"/>.</summary>
    public bool IsNewerThan(ReleaseVersion other) => Compare(this, other) > 0;

    /// <summary>Negative, zero or positive as <paramref name="left"/> comes before, with or after <paramref name="right"/>.</summary>
    public static int Compare(ReleaseVersion left, ReleaseVersion right)
    {
        ArgumentNullException.ThrowIfNull(left);
        ArgumentNullException.ThrowIfNull(right);
        return left.CompareCore(right);
    }

    private int CompareCore(ReleaseVersion other)
    {
        var core = (Major, Minor, Patch).CompareTo((other.Major, other.Minor, other.Patch));
        if (core != 0)
        {
            return core;
        }

        // A release ranks above its pre-releases; pre-releases compare identifier by identifier.
        if (PreRelease.Count == 0 || other.PreRelease.Count == 0)
        {
            return other.PreRelease.Count.CompareTo(PreRelease.Count);
        }

        for (var i = 0; i < Math.Min(PreRelease.Count, other.PreRelease.Count); i++)
        {
            var mine = PreRelease[i];
            var theirs = other.PreRelease[i];
            var compared = (TryNumber(mine, out var a), TryNumber(theirs, out var b)) switch
            {
                (true, true) => a.CompareTo(b),
                (true, false) => -1, // numeric identifiers rank below alphanumeric ones
                (false, true) => 1,
                _ => string.CompareOrdinal(mine, theirs),
            };
            if (compared != 0)
            {
                return compared;
            }
        }

        return PreRelease.Count.CompareTo(other.PreRelease.Count);
    }

    public override string ToString() =>
        string.Create(CultureInfo.InvariantCulture, $"{Major}.{Minor}.{Patch}") + (IsPreRelease ? "-" + string.Join('.', PreRelease) : string.Empty);

    private static bool TryNumber(string value, out int number) =>
        int.TryParse(value, NumberStyles.None, CultureInfo.InvariantCulture, out number);

    private static bool TryCoreNumber(string value, out int number) => TryNumber(value, out number) && !HasLeadingZero(value);

    /// <summary>A numeric identifier written with a leading zero ("01"), which SemVer forbids.</summary>
    private static bool HasLeadingZero(string value) => value.Length > 1 && value[0] == '0' && value.All(char.IsAsciiDigit);

    private static bool IsIdentifier(string value) => value.Length > 0 && value.All(c => char.IsAsciiLetterOrDigit(c) || c == '-');
}
