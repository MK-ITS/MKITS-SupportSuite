// SPDX-License-Identifier: AGPL-3.0-only
// Copyright (C) MK-ITSolutions and contributors

using System.Collections.Concurrent;
using System.Net;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.Logging;
using MKITS.SupportSuite.Server.Infrastructure.ReverseProxy;

namespace MKITS.SupportSuite.Server.Tests.Infrastructure;

public sealed class UntrustedProxyWarningTests
{
    private static readonly IPAddress Proxy = IPAddress.Parse("172.30.80.9");

    [Fact]
    public async Task ForwardedForThatWasNotApplied_IsWarnedAboutOncePerSender()
    {
        var logger = new CollectingLogger();
        var applies = true; // stands in for the forwarded-headers middleware
        var middleware = new UntrustedProxyWarning(Next, logger);

        await middleware.InvokeAsync(Request(Proxy, forwarded: "203.0.113.5")); // trusted proxy: applied
        applies = false;
        await middleware.InvokeAsync(Request(Proxy, forwarded: null)); // no header at all
        Assert.Empty(logger.Warnings);

        // A forged X-Original-For does not hide it: the decision is made from the connection address.
        await middleware.InvokeAsync(Request(Proxy, forwarded: "203.0.113.5", original: "1.2.3.4"));
        await middleware.InvokeAsync(Request(Proxy, forwarded: "203.0.113.6"));
        Assert.Contains("172.30.80.9", Assert.Single(logger.Warnings), StringComparison.Ordinal);

        // Another sender cannot use up the warning: each address is reported once, up to a limit.
        for (var i = 1; i <= UntrustedProxyWarning.MaxAddresses + 5; i++)
        {
            await middleware.InvokeAsync(Request(IPAddress.Parse($"198.51.100.{i}"), forwarded: "203.0.113.7"));
        }

        Assert.Equal(UntrustedProxyWarning.MaxAddresses, logger.Warnings.Count);

        Task Next(HttpContext context)
        {
            if (applies)
            {
                context.Connection.RemoteIpAddress = IPAddress.Parse(context.Request.Headers["X-Forwarded-For"].ToString());
            }

            return Task.CompletedTask;
        }
    }

    private static DefaultHttpContext Request(IPAddress sender, string? forwarded, string? original = null)
    {
        var context = new DefaultHttpContext();
        context.Connection.RemoteIpAddress = sender;
        if (forwarded is not null)
        {
            context.Request.Headers["X-Forwarded-For"] = forwarded;
        }

        if (original is not null)
        {
            context.Request.Headers["X-Original-For"] = original;
        }

        return context;
    }

    private sealed class CollectingLogger : ILogger<UntrustedProxyWarning>
    {
        public ConcurrentQueue<string> Warnings { get; } = new();

        public IDisposable? BeginScope<TState>(TState state)
            where TState : notnull => null;

        public bool IsEnabled(LogLevel logLevel) => true;

        public void Log<TState>(LogLevel logLevel, EventId eventId, TState state, Exception? exception, Func<TState, Exception?, string> formatter)
        {
            if (logLevel == LogLevel.Warning)
            {
                Warnings.Enqueue(formatter(state, exception));
            }
        }
    }
}
