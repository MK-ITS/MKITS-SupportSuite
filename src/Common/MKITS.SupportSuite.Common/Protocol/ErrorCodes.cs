// SPDX-License-Identifier: AGPL-3.0-only
// Copyright (C) MK-ITSolutions and contributors

namespace MKITS.SupportSuite.Common.Protocol;

/// <summary>Stable values of <c>Error.code</c> (docs/protocol.md §7). Clients localize them; never change a value.</summary>
public static class ErrorCodes
{
    public const string ProtocolMismatch = "PROTOCOL_MISMATCH";
    public const string AuthFailed = "AUTH_FAILED";
    public const string IpBlocked = "IP_BLOCKED";
    public const string CodeInvalid = "CODE_INVALID";
    public const string CodeExpired = "CODE_EXPIRED";

    /// <summary>
    /// The code was valid but has already been used – usually the client was started a second time (a double click, a
    /// restart after closing it). Unlike <see cref="CodeInvalid"/>, it does not count toward an IP ban.
    /// </summary>
    public const string CodeUsed = "CODE_USED";
    public const string SessionEnded = "SESSION_ENDED";
    public const string ConsentDenied = "CONSENT_DENIED";
    public const string NotAuthorized = "NOT_AUTHORIZED";
    public const string RateLimited = "RATE_LIMITED";
    public const string MessageTooLarge = "MESSAGE_TOO_LARGE";
    public const string Internal = "INTERNAL";

    /// <summary>
    /// A permanent device connected again while its older connection was still open; the older one is closed with this
    /// code. Normal after a network change, but two machines with the same identity (a cloned VM) would take turns.
    /// </summary>
    public const string Superseded = "SUPERSEDED";

    /// <summary>An Admin withdrew the supporter's access (disabled, role or group permission changed) during the session.</summary>
    public const string AccessRevoked = "ACCESS_REVOKED";

    /// <summary>The login a viewer was opened with ended: logged out, or the password or second factor was changed.</summary>
    public const string LoginEnded = "LOGIN_ENDED";

    /// <summary>The session must be recorded (ADR-0031), but the agent cannot record.</summary>
    public const string RecordingUnsupported = "RECORDING_UNSUPPORTED";
}
