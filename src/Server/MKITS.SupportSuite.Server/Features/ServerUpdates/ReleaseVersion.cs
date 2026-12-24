// SPDX-License-Identifier: AGPL-3.0-only
// Copyright (C) MK-ITSolutions and contributors

using System.Globalization;

namespace MKITS.SupportSuite.Server.Features.ServerUpdates;

/// <summary>A semantic version (<c>v1.2.3</c>, <c>1.2.3-rc.1+abc</c>), ordered by the SemVer 2.0 precedence rules.</summary>
public sealed record ReleaseVersion(int Major, int Minor, int Patch, IReadOnlyList<string> PreRelease)
{
    /// <summary>Parses a version or tag; build metadata after <c>+</c> is ignored. <c>null</c> if it is none.</summary>
    public static ReleaseVersion? Parse(string? value)
    {
        var text = value?.Trim() ?? string.Empty;
        if (text.StartsWith('v') || text.StartsWith('V'))
        {
            text = text[1..];
        }

        var plus = text.IndexOf('+', StringComparison.Ordinal);
        if (plus >= 0)
        {
            text = text[..plus];
        }

        var dash = text.IndexOf('-', StringComparison.Ordinal);
        var core = (dash >= 0 ? text[..dash] : text).Split('.');
        var preRelease = dash >= 0 ? text[(dash + 1)..].Split('.') : [];
        if (core.Length != 3 || preRelease.Any(string.IsNullOrEmpty) || preRelease.Any(p => !p.All(c => char.IsAsciiLetterOrDigit(c) || c == '-'))
            || !TryNumber(core[0], out var major) || !TryNumber(core[1], out var minor) || !TryNumber(core[2], out var patch))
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
}
