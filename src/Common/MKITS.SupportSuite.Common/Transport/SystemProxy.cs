// SPDX-License-Identifier: AGPL-3.0-only
// Copyright (C) MK-ITSolutions and contributors

using System.Net;

namespace MKITS.SupportSuite.Common.Transport;

/// <summary>
/// The system's proxy (Windows: <c>HTTPS_PROXY</c> or the Internet settings; Linux: <c>HTTPS_PROXY</c>) with the
/// signed-in account's credentials, as browsers use it. .NET uses the system proxy without credentials, so a company
/// proxy that asks for authentication (NTLM, Kerberos) answered 407 and the client could not connect at all – while
/// the browser on the same computer could.
/// </summary>
public sealed class SystemProxy : IWebProxy
{
    private readonly IWebProxy _system;

    public SystemProxy(IWebProxy? system = null)
    {
        _system = system ?? HttpClient.DefaultProxy;

        // Credentials the proxy configuration already has (HTTPS_PROXY=http://user:password@proxy:3128) are kept.
        Credentials = _system.Credentials ?? CredentialCache.DefaultCredentials;
    }

    /// <summary>
    /// The configured proxy's own credentials, otherwise the current account's (none on Linux); offered only when the
    /// proxy asks for them.
    /// </summary>
    public ICredentials? Credentials { get; set; }

    public Uri? GetProxy(Uri destination) => _system.GetProxy(destination);

    public bool IsBypassed(Uri host) => _system.IsBypassed(host);

    /// <summary>A handler for update downloads that goes through the same proxy.</summary>
    public static HttpMessageHandler CreateHandler() => new SocketsHttpHandler { Proxy = new SystemProxy(), UseProxy = true };
}
