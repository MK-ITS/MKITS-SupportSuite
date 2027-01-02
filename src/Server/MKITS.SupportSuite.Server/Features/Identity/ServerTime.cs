// SPDX-License-Identifier: AGPL-3.0-only
// Copyright (C) MK-ITSolutions and contributors

using System.Globalization;

namespace MKITS.SupportSuite.Server.Features.Identity;

/// <summary>
/// The server's time for the message about a refused authenticator code: the usual reason is a phone or a server whose
/// clock is wrong, and only the two times side by side show which. Every HTTP answer has it anyway, it is no secret.
/// </summary>
public static class ServerTime
{
    /// <summary>With seconds and time zone; the order and separators of the user's language.</summary>
    public static string Text(TimeProvider timeProvider)
    {
        ArgumentNullException.ThrowIfNull(timeProvider);
        return timeProvider.GetUtcNow().UtcDateTime.ToString("G", CultureInfo.CurrentCulture) + " UTC";
    }
}
