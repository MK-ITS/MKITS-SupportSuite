// SPDX-License-Identifier: AGPL-3.0-only
// Copyright (C) MK-ITSolutions and contributors

using Microsoft.Extensions.Options;

namespace MKITS.SupportSuite.Server.Features.Branding;

/// <summary>Registration and the public branding files (ADR-0034); the portal shows them to customers without login.</summary>
public static class BrandingEndpoints
{
    public const string LogoPath = "/branding/logo";
    public const string StylesheetPath = "/branding.css";

    public static IServiceCollection AddMkitsBranding(this IServiceCollection services, IConfiguration configuration)
    {
        services.AddOptions<BrandingOptions>()
            .Bind(configuration.GetSection(BrandingOptions.SectionName))
            .ValidateOnStart();
        services.AddSingleton<BrandingOptionsValidator>();
        services.AddSingleton<IValidateOptions<BrandingOptions>>(provider => provider.GetRequiredService<BrandingOptionsValidator>());
        services.AddSingleton<SiteBranding>();
        return services;
    }

    public static IEndpointRouteBuilder MapBrandingEndpoints(this IEndpointRouteBuilder endpoints)
    {
        ArgumentNullException.ThrowIfNull(endpoints);

        endpoints.MapGet(LogoPath, (HttpContext context, SiteBranding branding) =>
        {
            if (!branding.HasLogo)
            {
                return Results.NotFound();
            }

            context.Response.Headers.CacheControl = "public, max-age=3600";
            return Results.Bytes(branding.Logo, branding.LogoContentType);
        });

        // Always answered (empty without an accent color), so the page can link it unconditionally.
        endpoints.MapGet(StylesheetPath, (HttpContext context, SiteBranding branding) =>
        {
            context.Response.Headers.CacheControl = "public, max-age=3600";
            return Results.Text(branding.Css ?? string.Empty, "text/css; charset=utf-8");
        });

        return endpoints;
    }
}
