// SPDX-License-Identifier: AGPL-3.0-only
// Copyright (C) MK-ITSolutions and contributors

using MKITS.SupportSuite.Server.Components;
using MKITS.SupportSuite.Server.Endpoints;
using MKITS.SupportSuite.Server.Features.Audit;
using MKITS.SupportSuite.Server.Features.Branding;
using MKITS.SupportSuite.Server.Features.Devices;
using MKITS.SupportSuite.Server.Features.Downloads;
using MKITS.SupportSuite.Server.Features.Identity;
using MKITS.SupportSuite.Server.Features.IpBans;
using MKITS.SupportSuite.Server.Features.Notifications;
using MKITS.SupportSuite.Server.Features.Recordings;
using MKITS.SupportSuite.Server.Features.Relay;
using MKITS.SupportSuite.Server.Features.ServerUpdates;
using MKITS.SupportSuite.Server.Features.Sessions;
using MKITS.SupportSuite.Server.Infrastructure;
using MKITS.SupportSuite.Server.Infrastructure.Data;
using MKITS.SupportSuite.Server.Infrastructure.Monitoring;
using MKITS.SupportSuite.Server.Infrastructure.Security;

var builder = WebApplication.CreateBuilder(args);

// ---- services ----
builder.AddMkitsInfrastructure();
builder.Services
    .AddMkitsDatabase()
    .AddMkitsAudit(builder.Configuration)
    .AddMkitsIpBans(builder.Configuration)
    .AddMkitsRateLimits(builder.Configuration)
    .AddMkitsMetrics(builder.Configuration)
    .AddMkitsNotifications(builder.Configuration)
    .AddMkitsServerUpdates(builder.Configuration)
    .AddMkitsSessions(builder.Configuration)
    .AddMkitsRecordings(builder.Configuration)
    .AddMkitsDevices()
    .AddMkitsRelay()
    .AddMkitsDownloads()
    .AddMkitsBranding(builder.Configuration)
    .AddMkitsIdentity(builder.Environment, builder.Configuration);

// Web UI (ADR-0020): static SSR by default, interactive server rendering per page.
builder.Services.AddRazorComponents().AddInteractiveServerComponents();

var app = builder.Build();

// ---- startup tasks ----
app.PrepareDataDirectory();
if (!await app.InitializeDatabaseAsync().ConfigureAwait(false))
{
    await app.DisposeAsync().ConfigureAwait(false); // writes out the log: it says why
    return 1;
}

if (AdminRecoveryCommand.IsRequested(args))
{
    // Emergency access from the server's command line (ADR-0038); the web server is not started.
    return await AdminRecoveryCommand.RunAsync(app.Services, args, Console.Out).ConfigureAwait(false);
}

await app.InitializeIdentityAsync().ConfigureAwait(false);
await app.InitializeSessionsAsync().ConfigureAwait(false);
await app.Services.GetRequiredService<IpBanService>().ReloadAsync().ConfigureAwait(false);
await app.Services.GetRequiredService<IAuditLog>()
    .WriteAsync(new AuditEntry(AuditEventTypes.ServerStarted, AuditActorType.System))
    .ConfigureAwait(false);

// ---- middleware (order matters) ----
app.UseMkitsForwardedHeaders();       // 1. real client IP from trusted proxies
app.UseMiddleware<IpBanMiddleware>(); // 2. reject banned networks before anything else runs (incl. WebSocket upgrades)
app.UseMkitsWebBasics();              // 3. security headers, localization, error handling (also for the limits below)
app.UseRateLimiter();                 //    per-address limits for auth forms and WebSocket connections (4.4)
app.UseWebSockets();                  //    WebSocket support for the relay (/ws/agent, /ws/viewer)
app.UseAuthentication();              // 4. who is it
app.UseAuthorization();               // 5. may they
app.UseAntiforgery();                 // 6. CSRF protection for forms

// ---- endpoints ----
app.MapHealthChecks("/health");
app.MapMetricsEndpoint();
app.MapSystemEndpoints();
app.MapAccountEndpoints();
app.MapRelayEndpoints();
app.MapViewerPage();
app.MapPortalEndpoints();
app.MapBrandingEndpoints();
app.MapAuditEndpoints();
app.MapRecordingEndpoints();
app.MapStaticAssets();
app.MapRazorComponents<App>().AddInteractiveServerRenderMode();

await app.RunAsync().ConfigureAwait(false);
return 0;

/// <summary>
/// Entry point type. Declared partial so integration tests can use <c>WebApplicationFactory&lt;Program&gt;</c>.
/// </summary>
public partial class Program;
