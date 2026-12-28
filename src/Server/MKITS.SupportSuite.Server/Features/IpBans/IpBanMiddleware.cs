// SPDX-License-Identifier: AGPL-3.0-only
// Copyright (C) MK-ITSolutions and contributors

using System.Globalization;
using System.Net;
using System.Text.Encodings.Web;
using Microsoft.Extensions.Localization;
using Microsoft.Net.Http.Headers;
using MKITS.SupportSuite.Server.Infrastructure.Localization;

namespace MKITS.SupportSuite.Server.Features.IpBans;

/// <summary>
/// Rejects requests (including WebSocket upgrades) from banned or denied networks with a 403.
/// Runs directly after the forwarded-headers middleware, before authentication and endpoints.
/// No ban details are returned (duration, reason), so attackers learn nothing about them; a browser page only says that
/// the address is blocked and which address it is.
/// </summary>
public sealed class IpBanMiddleware(RequestDelegate next, IpBanService ipBanService, IStringLocalizer<SharedResource> localizer)
{
    public Task InvokeAsync(HttpContext context)
    {
        ArgumentNullException.ThrowIfNull(context);

        if (!ipBanService.IsAllowed(context.Connection.RemoteIpAddress))
        {
            context.Response.StatusCode = StatusCodes.Status403Forbidden;

            // A person in a browser (a customer, a supporter behind the same address) learns why and which address to
            // give the administrator – an empty page left them guessing. Agents, WebSockets and API calls get nothing.
            return WantsPage(context.Request) && context.Connection.RemoteIpAddress is { } address
                ? WritePageAsync(context, IpNetworks.Normalize(address))
                : Task.CompletedTask;
        }

        return next(context);
    }

    private static bool WantsPage(HttpRequest request) =>
        HttpMethods.IsGet(request.Method)
        && !request.HttpContext.WebSockets.IsWebSocketRequest
        && AcceptsHtml(request.Headers.Accept.ToString());

    /// <summary>Whether an <c>Accept</c> header lists <c>text/html</c> with a quality above zero.</summary>
    internal static bool AcceptsHtml(string accept) =>
        MediaTypeHeaderValue.TryParseList([accept], out var types)
        && types.Any(t => t.MediaType.Equals("text/html", StringComparison.OrdinalIgnoreCase) && t.Quality != 0);

    private Task WritePageAsync(HttpContext context, IPAddress address)
    {
        // Localization runs later in the pipeline: pick the language from Accept-Language here.
        var culture = CultureFor(context.Request.Headers.AcceptLanguage.ToString());
        var previous = CultureInfo.CurrentUICulture;
        string title, text;
        CultureInfo.CurrentUICulture = culture;
        try
        {
            title = localizer["Blocked_Title"];
            text = localizer["Blocked_Text", address.ToString()];
        }
        finally
        {
            CultureInfo.CurrentUICulture = previous;
        }

        var html = HtmlEncoder.Default;
        context.Response.ContentType = "text/html; charset=utf-8";
        context.Response.Headers.CacheControl = "no-store";
        context.Response.Headers.XContentTypeOptions = "nosniff";
        context.Response.Headers.ContentSecurityPolicy = "default-src 'none'";
        return context.Response.WriteAsync(
            $"<!DOCTYPE html><html lang=\"{culture.TwoLetterISOLanguageName}\"><head><meta charset=\"utf-8\"><title>{html.Encode(title)}</title></head>"
            + $"<body><h1>{html.Encode(title)}</h1><p>{html.Encode(text)}</p></body></html>",
            context.RequestAborted);
    }

    /// <summary>The first supported language of an <c>Accept-Language</c> header (by quality), English otherwise.</summary>
    internal static CultureInfo CultureFor(string acceptLanguage)
    {
        var preferred = StringWithQualityHeaderValue.TryParseList([acceptLanguage], out var values)
            ? values.Where(v => v.Quality != 0)
                .OrderByDescending(v => v.Quality ?? 1)
                .Select(v => v.Value.Value?.Split('-')[0])
                .FirstOrDefault(language => LocalizationSetup.SupportedCultures.Contains(language, StringComparer.OrdinalIgnoreCase))
            : null;
        return CultureInfo.GetCultureInfo(preferred?.ToLowerInvariant() ?? LocalizationSetup.DefaultCulture);
    }
}
