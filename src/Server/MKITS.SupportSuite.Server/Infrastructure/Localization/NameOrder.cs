// SPDX-License-Identifier: AGPL-3.0-only
// Copyright (C) MK-ITSolutions and contributors

using System.Globalization;

namespace MKITS.SupportSuite.Server.Infrastructure.Localization;

/// <summary>
/// Order of names in lists as people expect it: in the user's language, ignoring case, numbers by value (<c>PC-2</c>
/// before <c>PC-10</c>). SQLite compares bytes: <c>Zebra</c> before <c>apple</c>, and umlauts last.
/// </summary>
public static class NameOrder
{
    public static StringComparer Comparer =>
        StringComparer.Create(CultureInfo.CurrentCulture, CompareOptions.IgnoreCase | CompareOptions.NumericOrdering);
}
