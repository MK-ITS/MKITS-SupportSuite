// SPDX-License-Identifier: AGPL-3.0-only
// Copyright (C) MK-ITSolutions and contributors

using System.Text.RegularExpressions;
using Microsoft.Extensions.Options;
using MKITS.SupportSuite.Server.Infrastructure.Configuration;

namespace MKITS.SupportSuite.Server.Features.Branding;

/// <summary>
/// The operator's branding (ADR-0034), bound from <c>Mkits:Branding</c>: name, logo, accent color and a text for the
/// customer portal. Everything is optional; without it the web UI shows the product name.
/// </summary>
public sealed class BrandingOptions
{
    public const string SectionName = "Mkits:Branding";

    /// <summary>Shown in the header, page titles and the customer portal, e.g. <c>Contoso IT</c>.</summary>
    public string? OrganizationName { get; set; }

    /// <summary>
    /// File name of the logo in <c>&lt;data&gt;/branding/</c> (PNG, JPEG or WebP, at most 512 KB), e.g. <c>logo.png</c>.
    /// No SVG: it can carry scripts.
    /// </summary>
    public string? LogoFile { get; set; }

    /// <summary>Accent color for buttons and links, <c>#RRGGBB</c>.</summary>
    public string? AccentColor { get; set; }

    /// <summary>Plain text for customers on the portal, e.g. how to reach the support team.</summary>
    public string? PortalText { get; set; }
}

/// <summary>Checks the branding at startup, so a mistake shows up immediately and not as a broken page.</summary>
public sealed partial class BrandingOptionsValidator(DataDirectory dataDirectory) : IValidateOptions<BrandingOptions>
{
    public const int MaxNameLength = 80;
    public const int MaxPortalTextLength = 1000;
    public const int MaxLogoBytes = 512 * 1024;

    public ValidateOptionsResult Validate(string? name, BrandingOptions options)
    {
        ArgumentNullException.ThrowIfNull(options);
        var failures = new List<string>();

        if (options.OrganizationName is { } organization &&
            (organization.Length > MaxNameLength || organization.Any(char.IsControl)))
        {
            failures.Add($"{BrandingOptions.SectionName}:OrganizationName must be at most {MaxNameLength} characters without control characters.");
        }

        if (!string.IsNullOrEmpty(options.AccentColor) && !ColorPattern().IsMatch(options.AccentColor))
        {
            failures.Add($"{BrandingOptions.SectionName}:AccentColor must be a color like #0B5CAD.");
        }

        if (options.PortalText is { Length: > MaxPortalTextLength })
        {
            failures.Add($"{BrandingOptions.SectionName}:PortalText must be at most {MaxPortalTextLength} characters.");
        }

        if (!string.IsNullOrEmpty(options.LogoFile) && CheckLogo(options.LogoFile) is { } logoProblem)
        {
            failures.Add($"{BrandingOptions.SectionName}:LogoFile {logoProblem}");
        }

        return failures.Count == 0 ? ValidateOptionsResult.Success : ValidateOptionsResult.Fail(failures);
    }

    /// <summary>The logo's path in the data directory; only a plain file name is accepted (no directories).</summary>
    public string LogoPath(string fileName) => Path.Combine(dataDirectory.BrandingPath, fileName);

    /// <summary>The image type from the file's first bytes (not its name), or <c>null</c> for anything else.</summary>
    public static string? ContentTypeOf(ReadOnlySpan<byte> data)
    {
        if (data.StartsWith(PngSignature))
        {
            return "image/png";
        }

        if (data.StartsWith(JpegSignature))
        {
            return "image/jpeg";
        }

        return data.Length >= 12 && data[..4].SequenceEqual("RIFF"u8) && data.Slice(8, 4).SequenceEqual("WEBP"u8) ? "image/webp" : null;
    }

    private string? CheckLogo(string fileName)
    {
        if (fileName != Path.GetFileName(fileName) || fileName is "." or ".." || fileName.IndexOfAny(Path.GetInvalidFileNameChars()) >= 0)
        {
            return "must be a file name in the data directory's branding folder, without directories.";
        }

        var path = LogoPath(fileName);
        var info = new FileInfo(path);
        if (!info.Exists)
        {
            return $"not found: {path}.";
        }

        if (info.Length > MaxLogoBytes)
        {
            return $"is larger than {MaxLogoBytes / 1024} KB.";
        }

        Span<byte> header = stackalloc byte[12];
        using var stream = info.OpenRead();
        var read = stream.ReadAtLeast(header, header.Length, throwOnEndOfStream: false);
        return ContentTypeOf(header[..read]) is null ? "must be a PNG, JPEG or WebP image." : null;
    }

    private static ReadOnlySpan<byte> PngSignature => [0x89, 0x50, 0x4E, 0x47, 0x0D, 0x0A, 0x1A, 0x0A];

    private static ReadOnlySpan<byte> JpegSignature => [0xFF, 0xD8, 0xFF];

    [GeneratedRegex("^#[0-9A-Fa-f]{6}$")]
    private static partial Regex ColorPattern();
}
