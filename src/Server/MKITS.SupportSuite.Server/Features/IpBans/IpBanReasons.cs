// SPDX-License-Identifier: AGPL-3.0-only
// Copyright (C) MK-ITSolutions and contributors

using Microsoft.Extensions.Localization;

namespace MKITS.SupportSuite.Server.Features.IpBans;

/// <summary>The reason stored with an automatic ban (<c>auto:login</c>) and its text for people.</summary>
public static class IpBanReasons
{
    private const string AutomaticPrefix = "auto:";

    public static string Automatic(string failureKind) => AutomaticPrefix + failureKind;

    /// <summary>The text of an automatic ban's reason in the current language; an Admin's own reason stays as it is.</summary>
    public static string Describe(string reason, IStringLocalizer localizer)
    {
        ArgumentNullException.ThrowIfNull(reason);
        ArgumentNullException.ThrowIfNull(localizer);
        if (!reason.StartsWith(AutomaticPrefix, StringComparison.Ordinal))
        {
            return reason;
        }

        var text = localizer["IpBans_Reason_" + reason[AutomaticPrefix.Length..]];
        return text.ResourceNotFound ? reason : text.Value;
    }

    /// <summary>The stored reasons whose text contains <paramref name="search"/>: people search for what they see.</summary>
    public static IReadOnlyList<string> Matching(string? search, IStringLocalizer localizer) =>
        string.IsNullOrWhiteSpace(search)
            ? []
            : FailureKinds.All.Select(Automatic)
                .Where(reason => Describe(reason, localizer).Contains(search.Trim(), StringComparison.CurrentCultureIgnoreCase))
                .ToList();
}
