// SPDX-License-Identifier: AGPL-3.0-only
// Copyright (C) MK-ITSolutions and contributors

using Microsoft.AspNetCore.Mvc;
using Microsoft.Extensions.Options;
using MKITS.SupportSuite.Common.Sessions;
using MKITS.SupportSuite.Server.Features.Sessions;
using MKITS.SupportSuite.Server.Infrastructure.Configuration;

namespace MKITS.SupportSuite.Server.Features.Downloads;

/// <summary>Customer portal endpoints (docs/session-lifecycle.md §5).</summary>
public static class PortalEndpoints
{
    public const string DownloadPath = "/portal/download";

    /// <summary>The Windows client as installable agent (<c>MKITS-Agent.exe</c>) for Admins (ADR-0022).</summary>
    public const string AgentDownloadPath = "/admin/downloads/windows-agent";

    /// <summary>The installed Linux agent as Debian package for Admins (ADR-0025), x86_64 and arm64.</summary>
    public const string LinuxAgentDownloadPath = "/admin/downloads/linux-agent";

    public const string LinuxArm64AgentDownloadPath = "/admin/downloads/linux-agent-arm64";

    /// <summary>The supporters' desktop viewer (ADR-0032): <c>/downloads/viewer/{windows-x64|linux-x64|linux-arm64}</c>.</summary>
    public const string ViewerDownloadPath = "/downloads/viewer/{platform}";

    /// <summary>Platform names in <see cref="ViewerDownloadPath"/>.</summary>
    public static readonly IReadOnlyDictionary<ClientPlatform, string> ViewerPlatformNames = new Dictionary<ClientPlatform, string>
    {
        [ClientPlatform.WindowsX64] = "windows-x64",
        [ClientPlatform.LinuxX64] = "linux-x64",
        [ClientPlatform.LinuxArm64] = "linux-arm64",
    };

    /// <summary>File names of the Linux agent packages on download.</summary>
    public const string LinuxAgentFileName = "mkits-agent_amd64.deb";

    public const string LinuxArm64AgentFileName = "mkits-agent_arm64.deb";

    public static IServiceCollection AddMkitsDownloads(this IServiceCollection services)
    {
        services.AddSingleton<ClientCatalog>();
        return services;
    }

    public static IEndpointRouteBuilder MapPortalEndpoints(this IEndpointRouteBuilder endpoints)
    {
        ArgumentNullException.ThrowIfNull(endpoints);

        // POST (not GET): the code must not end up in proxy access logs or the browser history.
        // Antiforgery is validated automatically for form-bound minimal API endpoints.
        endpoints.MapPost(DownloadPath, DownloadAsync);

        // Same binary; the file name carries no code, so the installed agent never mistakes itself for an ad-hoc client.
        endpoints.MapGet(AgentDownloadPath, (HttpContext context, ClientCatalog catalog) =>
        {
            if (catalog.Get(ClientPlatform.WindowsX64) is not { } client)
            {
                return Results.NotFound();
            }

            context.Response.Headers.CacheControl = "no-store";
            return Results.File(client.FullPath, "application/octet-stream", "MKITS-Agent.exe");
        }).RequireAuthorization(Identity.Policies.Admin);

        // The desktop viewer for every supporter (it only works with a ticket from this server's web UI anyway).
        endpoints.MapGet(ViewerDownloadPath, (string platform, HttpContext context, ClientCatalog catalog) =>
        {
            var match = ViewerPlatformNames.FirstOrDefault(p => string.Equals(p.Value, platform, StringComparison.Ordinal));
            if (match.Value is null
                || !ClientCatalog.ViewerPackages.TryGetValue(match.Key, out var package)
                || catalog.FindFile(package.RelativePath) is not { } file)
            {
                return Results.NotFound();
            }

            context.Response.Headers.CacheControl = "no-store";
            return Results.File(file.FullName, "application/octet-stream", package.FileName);
        }).RequireAuthorization(Identity.Policies.Supporter);

        MapLinuxAgent(endpoints, LinuxAgentDownloadPath, ClientCatalog.LinuxAgentPackage, LinuxAgentFileName);
        MapLinuxAgent(endpoints, LinuxArm64AgentDownloadPath, ClientCatalog.LinuxArm64AgentPackage, LinuxArm64AgentFileName);

        // Agent auto-update (ADR-0023). Public: the files are not secret (open source, same as the portal download) and
        // integrity comes from the release signature that agents verify, not from the server.
        endpoints.MapGet("/api/agent-updates/{channel}", (string channel, ClientCatalog catalog) =>
            catalog.GetUpdate(channel) is { } update
                ? Results.Ok(new { manifest = Convert.ToBase64String(update.Manifest), signature = update.Signature })
                : Results.NotFound());
        endpoints.MapGet("/api/agent-updates/{channel}/file", (string channel, ClientCatalog catalog) =>
            catalog.GetUpdate(channel) is { } update
                ? Results.File(update.FilePath, "application/octet-stream", Path.GetFileName(update.FilePath))
                : Results.NotFound());
        return endpoints;
    }

    private static void MapLinuxAgent(IEndpointRouteBuilder endpoints, string path, string relativePath, string fileName) =>
        endpoints.MapGet(path, (HttpContext context, ClientCatalog catalog) =>
        {
            if (catalog.FindFile(relativePath) is not { } package)
            {
                return Results.NotFound();
            }

            context.Response.Headers.CacheControl = "no-store";
            return Results.File(package.FullName, "application/vnd.debian.binary-package", fileName);
        }).RequireAuthorization(Identity.Policies.Admin);

    private static async Task<IResult> DownloadAsync(
        HttpContext context,
        [FromForm] string? code,
        [FromForm] string? platform,
        SessionService sessions,
        ClientCatalog catalog,
        IOptions<MkitsOptions> options)
    {
        if (!Enum.TryParse<ClientPlatform>(platform, ignoreCase: false, out var clientPlatform) || !Enum.IsDefined(clientPlatform))
        {
            return Results.BadRequest();
        }

        var check = await sessions.CheckCodeAsync(code, context.Connection.RemoteIpAddress, context.RequestAborted).ConfigureAwait(false);
        if (check != CodeCheckResult.Valid)
        {
            return Results.Redirect(check switch
            {
                CodeCheckResult.Expired => "/?error=expired",
                CodeCheckResult.Used => "/?error=used",
                _ => "/?error=invalid",
            });
        }

        if (catalog.Get(clientPlatform) is not { } client)
        {
            return Results.NotFound();
        }

        var baseUri = new Uri(options.Value.PublicBaseUrl);
        var fileName = client.Package.CodeInFileName
            ? AdHocClientFileName.Build(baseUri.Host, baseUri.IsDefaultPort ? null : baseUri.Port, SessionCodeFormat.Normalize(code)!, client.Package.Extension)
            : AdHocClientFileName.Prefix + client.Package.Extension;

        context.Response.Headers.CacheControl = "no-store";
        return Results.File(client.FullPath, "application/octet-stream", fileName);
    }
}
