// SPDX-License-Identifier: AGPL-3.0-only
// Copyright (C) MK-ITSolutions and contributors

namespace MKITS.SupportSuite.Server.Infrastructure.ReverseProxy;

/// <summary>
/// Runs right after the forwarded-headers middleware: an <c>X-Forwarded-For</c> without the <c>X-Original-For</c> that
/// middleware leaves when it applies one came from an address that is not a trusted proxy, so the client address was
/// not taken from it. Behind a reverse proxy that means every
/// client appears as the proxy – IP bans then hit everybody at once. Logged once as a warning (one middleware instance
/// per application; the header can come from anyone, so it must not flood the log).
/// </summary>
public sealed partial class UntrustedProxyWarning(RequestDelegate next, ILogger<UntrustedProxyWarning> logger)
{
    private int _warned;

    public Task InvokeAsync(HttpContext context)
    {
        ArgumentNullException.ThrowIfNull(context);
        if (Volatile.Read(ref _warned) == 0
            && context.Request.Headers.ContainsKey("X-Forwarded-For")
            && !context.Request.Headers.ContainsKey("X-Original-For")
            && Interlocked.Exchange(ref _warned, 1) == 0)
        {
            LogUntrusted(logger, context.Connection.RemoteIpAddress?.ToString() ?? "unknown");
        }

        return next(context);
    }

    [LoggerMessage(Level = LogLevel.Warning, Message = "X-Forwarded-For from {Address}, which is not a trusted proxy: client addresses are not taken from it. If your reverse proxy has this address, add it to Mkits:ReverseProxy:KnownProxies or KnownNetworks – otherwise all clients appear as the proxy and IP bans hit everybody (logged once)")]
    private static partial void LogUntrusted(ILogger logger, string address);
}
