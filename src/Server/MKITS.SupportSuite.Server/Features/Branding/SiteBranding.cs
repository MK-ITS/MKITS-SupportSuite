// SPDX-License-Identifier: AGPL-3.0-only
// Copyright (C) MK-ITSolutions and contributors

using System.Globalization;
using Microsoft.Extensions.Options;
using MKITS.SupportSuite.Common;

namespace MKITS.SupportSuite.Server.Features.Branding;

/// <summary>
/// The validated branding (ADR-0034) for pages and endpoints. Read once at startup; a change needs a restart, like every
/// other setting. The logo and the colors are served as files (<see cref="BrandingEndpoints"/>), so the strict CSP
/// (no inline styles) stays as it is.
/// </summary>
public sealed class SiteBranding
{
    private readonly byte[]? _logo;

    public SiteBranding(IOptions<BrandingOptions> options, BrandingOptionsValidator validator)
    {
        ArgumentNullException.ThrowIfNull(options);
        ArgumentNullException.ThrowIfNull(validator);
        var value = options.Value;
        OrganizationName = string.IsNullOrWhiteSpace(value.OrganizationName) ? null : value.OrganizationName.Trim();
        PortalText = string.IsNullOrWhiteSpace(value.PortalText) ? null : value.PortalText.Trim();
        AccentColor = string.IsNullOrEmpty(value.AccentColor) ? null : value.AccentColor.ToUpperInvariant();
        if (!string.IsNullOrEmpty(value.LogoFile))
        {
            // Checked at startup (type, size, plain file name); read once, so a later change on disk has no effect.
            _logo = File.ReadAllBytes(validator.LogoPath(value.LogoFile));
            LogoContentType = BrandingOptionsValidator.ContentTypeOf(_logo);
        }

        Css = AccentColor is null ? null : BuildCss(AccentColor);
    }

    /// <summary>The operator's name, or <c>null</c> without branding.</summary>
    public string? OrganizationName { get; }

    /// <summary>What the header and the page titles show: the operator's name, otherwise the product's.</summary>
    public string DisplayName => OrganizationName ?? ProductInfo.Name;

    public string? PortalText { get; }

    public string? AccentColor { get; }

    public bool HasLogo => _logo is not null && LogoContentType is not null;

    public string? LogoContentType { get; }

    public ReadOnlyMemory<byte> Logo => _logo;

    /// <summary>Overrides of the theme's color variables, or <c>null</c> without an accent color.</summary>
    public string? Css { get; }

    /// <summary>
    /// The accent for the light theme, a lighter variant for the dark one (a dark accent on a dark background would be
    /// hard to read), and a text color on each that keeps buttons readable.
    /// </summary>
    internal static string BuildCss(string accent)
    {
        var (r, g, b) = Parse(accent);
        var (dr, dg, db) = (Mix(r), Mix(g), Mix(b));
        return string.Create(
            CultureInfo.InvariantCulture,
            $$"""
            :root { --primary: {{Hex(r, g, b)}}; --primary-text: {{TextOn(r, g, b)}}; }
            @media (prefers-color-scheme: dark) {
              :root { --primary: {{Hex(dr, dg, db)}}; --primary-text: {{TextOn(dr, dg, db)}}; }
            }

            """);

        static int Mix(int channel) => channel + (int)Math.Round((255 - channel) * 0.35);
    }

    private static (int R, int G, int B) Parse(string color) =>
        (Convert.ToInt32(color[1..3], 16), Convert.ToInt32(color[3..5], 16), Convert.ToInt32(color[5..7], 16));

    private static string Hex(int r, int g, int b) => string.Create(CultureInfo.InvariantCulture, $"#{r:x2}{g:x2}{b:x2}");

    /// <summary>Dark text on light colors, white on dark ones (WCAG relative luminance).</summary>
    private static string TextOn(int r, int g, int b) =>
        (0.2126 * Linear(r)) + (0.7152 * Linear(g)) + (0.0722 * Linear(b)) > 0.4 ? "#0b1420" : "#ffffff";

    private static double Linear(int channel)
    {
        var c = channel / 255.0;
        return c <= 0.03928 ? c / 12.92 : Math.Pow((c + 0.055) / 1.055, 2.4);
    }
}
