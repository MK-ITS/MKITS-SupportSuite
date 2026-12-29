// SPDX-License-Identifier: AGPL-3.0-only
// Copyright (C) MK-ITSolutions and contributors

using System.Globalization;
using System.Resources;

namespace MKITS.SupportSuite.Viewer.Desktop;

/// <summary>Localized texts (Resources/Strings.resx, Strings.de.resx) in the language of the operating system.</summary>
internal static class Ui
{
    private static readonly ResourceManager Resources = new("MKITS.SupportSuite.Viewer.Desktop.Resources.Strings", typeof(Ui).Assembly);

    public static string Get(string key) => Resources.GetString(key, CultureInfo.CurrentUICulture) ?? key;

    public static string Format(string key, params object?[] arguments) => string.Format(CultureInfo.CurrentCulture, Get(key), arguments);

    /// <summary>Text for a server or viewer error code; unknown codes are shown as they are.</summary>
    public static string ForError(string code) =>
        Resources.GetString("Viewer_Error_" + code, CultureInfo.CurrentUICulture) ?? Format("Viewer_Error_Generic", code);

    /// <summary>
    /// "File transfer failed: name – why" for the reasons the supporter can act on; just the name for others. The
    /// reason may come from the customer's side: it only selects a text and is never shown itself.
    /// </summary>
    public static string ForTransferFailure(string fileName, string reason) =>
        Resources.GetString("Viewer_FileReason_" + reason, CultureInfo.CurrentUICulture) is { } why
            ? Format("Viewer_FileFailedBecause", fileName, why)
            : Format("Viewer_FileFailed", fileName);

    /// <summary>Text for an end reason (e.g. <c>ended_by_customer</c>).</summary>
    public static string ForEndReason(string reason) =>
        Resources.GetString("Sessions_EndReason_" + reason, CultureInfo.CurrentUICulture) ?? reason;
}
