// SPDX-License-Identifier: AGPL-3.0-only
// Copyright (C) MK-ITSolutions and contributors

using System.Collections.Concurrent;
using System.Net;

namespace MKITS.SupportSuite.Server.Infrastructure.ReverseProxy;

/// <summary>
/// Wraps the forwarded-headers middleware: a request that carried <c>X-Forwarded-For</c> but still has the connection's
/// own address afterwards came from a sender that is not a trusted proxy, so the client address was not taken from the
/// header. Behind a reverse proxy that means every client appears as the proxy – the usual sign of a missing
/// <c>KnownNetworks</c> entry. Decided from the connection address itself, not from headers a caller could forge.
/// Warned once per sender address, for at most <see cref="MaxAddresses"/> addresses (anyone can send the header, so it
/// must not flood the log – nor can one sender use up the warning for the real proxy).
/// </summary>
public sealed partial class UntrustedProxyWarning(RequestDelegate next, ILogger<UntrustedProxyWarning> logger)
{
    internal const int MaxAddresses = 16;

    private readonly ConcurrentDictionary<IPAddress, byte> _warned = new();

    public async Task InvokeAsync(HttpContext context)
    {
        ArgumentNullException.ThrowIfNull(context);
        var connection = context.Connection.RemoteIpAddress;
        var forwarded = context.Request.Headers.ContainsKey("X-Forwarded-For");

        await next(context).ConfigureAwait(false);

        if (forwarded && connection is not null && connection.Equals(context.Connection.RemoteIpAddress)
            && _warned.Count < MaxAddresses && _warned.TryAdd(connection, 0))
        {
            LogUntrusted(logger, connection.ToString());
        }
    }

    [LoggerMessage(Level = LogLevel.Warning, Message = "X-Forwarded-For from {Address}, which is not a trusted proxy: client addresses are not taken from it. If your reverse proxy has this address, add it to Mkits:ReverseProxy:KnownProxies or KnownNetworks – otherwise all clients appear as the proxy and IP bans hit everybody (logged once per address)")]
    private static partial void LogUntrusted(ILogger logger, string address);
}
