// SPDX-License-Identifier: AGPL-3.0-only
// Copyright (C) MK-ITSolutions and contributors

using System.Globalization;
using System.Text;
using System.Text.Encodings.Web;
using Microsoft.Extensions.Localization;
using MKITS.SupportSuite.Server.Features.Branding;
using MKITS.SupportSuite.Server.Features.IpBans;

namespace MKITS.SupportSuite.Server.Infrastructure.ErrorPages;

/// <summary>
/// Error responses without a body for a person in a browser: a short page in their language instead of the JSON that
/// API clients get (or, for the rate limits, nothing at all). Used by the exception handler and the status code pages;
/// must be registered before <c>AddProblemDetails</c>, the first writer that can write wins.
/// Says nothing about the cause – that is in the log.
/// </summary>
public sealed class BrowserErrorPageWriter(IStringLocalizer<SharedResource> localizer, SiteBranding branding) : IProblemDetailsWriter
{
    public bool CanWrite(ProblemDetailsContext context)
    {
        ArgumentNullException.ThrowIfNull(context);
        return IpBanMiddleware.AcceptsHtml(context.HttpContext.Request.Headers.Accept.ToString());
    }

    public async ValueTask WriteAsync(ProblemDetailsContext context)
    {
        ArgumentNullException.ThrowIfNull(context);

        var response = context.HttpContext.Response;
        response.ContentType = "text/html; charset=utf-8";
        response.Headers.CacheControl = "no-store";
        await response.WriteAsync(Render(TextKey(response.StatusCode)), context.HttpContext.RequestAborted).ConfigureAwait(false);
    }

    /// <summary>Prefix of the resource keys (<c>…_Title</c>, <c>…_Text</c>) that explain a status code.</summary>
    internal static string TextKey(int statusCode) => statusCode switch
    {
        StatusCodes.Status400BadRequest => "ErrorPage_BadRequest",
        StatusCodes.Status404NotFound => "ErrorPage_NotFound",
        StatusCodes.Status429TooManyRequests => "ErrorPage_TooManyRequests",
        _ => "ErrorPage_Other",
    };

    private string Render(string key)
    {
        var encoder = HtmlEncoder.Default;
        var title = encoder.Encode(localizer[key + "_Title"]);
        var page = new StringBuilder()
            .Append(CultureInfo.InvariantCulture, $"<!DOCTYPE html><html lang=\"{CultureInfo.CurrentUICulture.TwoLetterISOLanguageName}\"><head><meta charset=\"utf-8\">")
            .Append("<meta name=\"viewport\" content=\"width=device-width, initial-scale=1.0\">")
            .Append(CultureInfo.InvariantCulture, $"<title>{title} – {encoder.Encode(branding.DisplayName)}</title>")
            .Append("<link rel=\"stylesheet\" href=\"/css/app.css\">");
        if (branding.Css is not null)
        {
            page.Append(CultureInfo.InvariantCulture, $"<link rel=\"stylesheet\" href=\"{BrandingEndpoints.StylesheetPath}\">");
        }

        return page
            .Append(CultureInfo.InvariantCulture, $"</head><body><main id=\"main\"><section class=\"card narrow\"><h1>{title}</h1>")
            .Append(CultureInfo.InvariantCulture, $"<p>{encoder.Encode(localizer[key + "_Text"])}</p>")
            .Append(CultureInfo.InvariantCulture, $"<p><a href=\"/\">{encoder.Encode(localizer["ErrorPage_Home"])}</a></p></section></main></body></html>")
            .ToString();
    }
}
