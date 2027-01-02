// SPDX-License-Identifier: AGPL-3.0-only
// Copyright (C) MK-ITSolutions and contributors

using System.Globalization;
using System.Resources;
using MKITS.SupportSuite.Agent.Core.Sessions;

namespace MKITS.SupportSuite.Agent.Windows.UI;

/// <summary>Localized UI texts (Resources/Strings.resx, Strings.de.resx) in the user's Windows display language.</summary>
internal static class UiText
{
    private static readonly ResourceManager Resources = new("MKITS.SupportSuite.Agent.Windows.Resources.Strings", typeof(UiText).Assembly);

    public static string Get(string key) => Resources.GetString(key, CultureInfo.CurrentUICulture) ?? key;

    public static string Format(string key, params object?[] arguments) => string.Format(CultureInfo.CurrentCulture, Get(key), arguments);

    /// <summary>
    /// "File transfer failed: name – why" for the reasons the user can act on (disk full, damaged on the way, the other
    /// side stopped answering …); just the name for others. The reason may come from the other side: it only selects a
    /// text.
    /// </summary>
    public static string ForTransferFailure(string fileName, string reason) =>
        Resources.GetString("File_Reason_" + reason, CultureInfo.CurrentUICulture) is { } why
            ? Format("File_FailedBecause", fileName, why)
            : Format("File_Failed", fileName);

    /// <summary>Message for a protocol error code (docs/protocol.md §7).</summary>
    public static string ForError(string? code, TimeProvider? timeProvider = null) =>
        code is null ? Get("Status_Ended")
        : code == ConnectionErrors.CertificateInvalid // most often a wrong clock: show it
            ? Format("Error_" + code, (timeProvider ?? TimeProvider.System).GetLocalNow().ToString("f", CultureInfo.CurrentCulture))
        : Resources.GetString("Error_" + code, CultureInfo.CurrentUICulture) ?? Format("Error_Generic", code);
}
