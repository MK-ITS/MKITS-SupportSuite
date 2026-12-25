// SPDX-License-Identifier: AGPL-3.0-only
// Copyright (C) MK-ITSolutions and contributors

using System.Net;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.AspNetCore.TestHost;
using Microsoft.Data.Sqlite;
using Microsoft.Extensions.DependencyInjection;

namespace MKITS.SupportSuite.Server.Tests;

/// <summary>
/// Test host for integration tests: uses a temporary data directory that is deleted afterwards,
/// so tests never write into the source tree.
/// Requests may set the header <see cref="TestRemoteIpHeader"/> to simulate a client address.
/// </summary>
public sealed class MkitsWebApplicationFactory : WebApplicationFactory<Program>
{
    /// <summary>Test-only header: the value becomes <c>HttpContext.Connection.RemoteIpAddress</c>.</summary>
    public const string TestRemoteIpHeader = "X-Test-Remote-Ip";

    public string DataDirectory { get; } = Path.Combine(Path.GetTempPath(), $"mkits-tests-{Guid.NewGuid():N}");

    /// <summary>Optional service overrides (e.g. a manual <see cref="TimeProvider"/>), applied after the app's registrations.</summary>
    public Action<IServiceCollection>? ConfigureServices { get; init; }

    /// <summary>Optional configuration values (e.g. <c>Mkits:Sessions:ConsentTimeout</c>).</summary>
    public IReadOnlyDictionary<string, string>? Settings { get; init; }

    protected override void ConfigureWebHost(IWebHostBuilder builder)
    {
        ArgumentNullException.ThrowIfNull(builder);

        builder.UseEnvironment("Testing");
        builder.UseSetting("Mkits:DataDirectory", DataDirectory);
        builder.UseSetting("Mkits:PublicBaseUrl", "https://support.example.test");
        builder.UseSetting("Mkits:Updates:CheckForServerUpdates", "false"); // tests never reach out to the internet
        foreach (var (key, value) in Settings ?? new Dictionary<string, string>())
        {
            builder.UseSetting(key, value);
        }
        builder.ConfigureTestServices(services =>
        {
            services.AddSingleton<IStartupFilter, TestRemoteIpStartupFilter>();
            ConfigureServices?.Invoke(services);
        });
    }

    protected override void Dispose(bool disposing)
    {
        base.Dispose(disposing);

        if (disposing && Directory.Exists(DataDirectory))
        {
            // Pooled SQLite connections keep the file open (blocks deletion on Windows).
            // Background work of the stopped host may release its last connection a moment later (Windows file locks).
            for (var attempt = 1; attempt <= 25; attempt++)
            {
                SqliteConnection.ClearAllPools();
                try
                {
                    Directory.Delete(DataDirectory, recursive: true);
                    break;
                }
                catch (IOException)
                {
                    // Still locked after 5 s on a busy runner: leave the temporary directory behind rather than
                    // failing a test whose assertions all passed (it lives in the temp folder only).
                    Thread.Sleep(200);
                }
            }
        }
    }

    /// <summary>Runs before every other middleware (startup filters wrap the whole pipeline).</summary>
    private sealed class TestRemoteIpStartupFilter : IStartupFilter
    {
        public Action<IApplicationBuilder> Configure(Action<IApplicationBuilder> next) => app =>
        {
            app.Use((HttpContext context, RequestDelegate nextMiddleware) =>
            {
                if (context.Request.Headers.TryGetValue(TestRemoteIpHeader, out var value)
                    && IPAddress.TryParse(value.ToString(), out var address))
                {
                    context.Connection.RemoteIpAddress = address;
                }

                return nextMiddleware(context);
            });
            next(app);
        };
    }
}
