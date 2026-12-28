// SPDX-License-Identifier: AGPL-3.0-only
// Copyright (C) MK-ITSolutions and contributors

using MKITS.SupportSuite.Common.Protocol;

namespace MKITS.SupportSuite.Viewer.Core.Sessions;

/// <summary>
/// Error codes the viewer raises itself, in addition to the server's <c>ErrorCodes</c>. The same codes as the browser
/// viewer, so both use the same texts.
/// </summary>
public static class ViewerErrors
{
    /// <summary>The server could not be reached.</summary>
    public const string ConnectionFailed = "CONNECTION_FAILED";

    /// <summary>The connection dropped before the session ended. Tickets are single-use: reopen from the browser.</summary>
    public const string ConnectionLost = "CONNECTION_LOST";

    /// <summary>A permanent device's key exchange was not signed by its enrolled key (possible man in the middle).</summary>
    public const string DeviceSignatureInvalid = "DEVICE_SIGNATURE_INVALID";

    /// <summary>The agent's ephemeral key was unusable.</summary>
    public const string KeyExchangeFailed = "KEY_EXCHANGE_FAILED";

    /// <summary>
    /// Whether opening the session again from the browser can help: the connection was lost or never made, or the
    /// link's one-time ticket was refused (<c>AUTH_FAILED</c>) – it lives a minute, and the browser's "open the app?"
    /// question, a slow first start or the trust question for a new server can take longer. The browser holds the
    /// sign-in and gets a fresh ticket.
    /// </summary>
    public static bool OffersReopen(string? errorCode) =>
        errorCode is ConnectionLost or ConnectionFailed or ErrorCodes.AuthFailed;
}

/// <summary>Why <see cref="ViewerSession.RunAsync"/> returned.</summary>
/// <param name="EndReason">Server end reason (e.g. <c>ended_by_customer</c>) when the session ended.</param>
/// <param name="ErrorCode">A server <c>ErrorCodes</c> value or one of <see cref="ViewerErrors"/> when it did not end normally.</param>
public sealed record ViewerSessionResult(string? EndReason, string? ErrorCode)
{
    /// <summary><c>true</c> if the session ended normally or the viewer was closed locally.</summary>
    public bool Succeeded => ErrorCode is null;
}
