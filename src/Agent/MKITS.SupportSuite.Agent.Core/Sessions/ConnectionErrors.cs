// SPDX-License-Identifier: AGPL-3.0-only
// Copyright (C) MK-ITSolutions and contributors

using System.Security.Authentication;

namespace MKITS.SupportSuite.Agent.Core.Sessions;

/// <summary>
/// Why the client could not reach the server – reported to the customer like the server's error codes (upper case),
/// but never sent over the wire. A generic "connection failed (INTERNAL)" gave the customer nothing to act on.
/// </summary>
public static class ConnectionErrors
{
    /// <summary>
    /// The TLS handshake failed: the server's certificate could not be verified. Often the computer's date is wrong (an
    /// old PC with an empty clock battery) or a proxy intercepts the connection.
    /// </summary>
    public const string CertificateInvalid = "CERTIFICATE_INVALID";

    /// <summary>No connection to the server: no network, name not found, refused, or the proxy answered with an error.</summary>
    public const string ServerUnreachable = "SERVER_UNREACHABLE";

    /// <summary>The code for a failed connection attempt.</summary>
    public static string Classify(Exception exception)
    {
        for (Exception? current = exception; current is not null; current = current.InnerException)
        {
            if (current is AuthenticationException)
            {
                return CertificateInvalid;
            }
        }

        return ServerUnreachable;
    }
}
