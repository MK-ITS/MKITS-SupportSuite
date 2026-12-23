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
    [Fact]
    public async Task ForwardedForFromAnUntrustedAddress_IsWarnedAboutOnce()
    {
        var logger = new CollectingLogger();
        var passed = 0;
        var middleware = new UntrustedProxyWarning(Next, logger);

        await middleware.InvokeAsync(Request(forwarded: "203.0.113.5", original: "172.30.80.1")); // applied by a trusted proxy
        await middleware.InvokeAsync(Request(forwarded: null, original: null)); // no proxy at all
        Assert.Empty(logger.Warnings);

        await middleware.InvokeAsync(Request(forwarded: "203.0.113.5", original: null)); // ignored: the sender is not trusted
        await middleware.InvokeAsync(Request(forwarded: "203.0.113.6", original: null));

        var warning = Assert.Single(logger.Warnings);
        Assert.Contains("172.30.80.9", warning, StringComparison.Ordinal);
        Assert.Contains("KnownNetworks", warning, StringComparison.Ordinal);
        Assert.Equal(4, passed);

        Task Next(HttpContext context)
        {
            passed++;
            return Task.CompletedTask;
        }
    }

    private static DefaultHttpContext Request(string? forwarded, string? original)
    {
        var context = new DefaultHttpContext();
        context.Connection.RemoteIpAddress = IPAddress.Parse("172.30.80.9");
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
