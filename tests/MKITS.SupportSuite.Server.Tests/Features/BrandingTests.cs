// SPDX-License-Identifier: AGPL-3.0-only
// Copyright (C) MK-ITSolutions and contributors

using System.Net;
using Microsoft.Extensions.DependencyInjection;
using MKITS.SupportSuite.Server.Features.Branding;

namespace MKITS.SupportSuite.Server.Tests.Features;

/// <summary>The operator's branding (ADR-0034): name, logo, accent color and portal text.</summary>
public sealed class BrandingTests
{
    // A 1×1 PNG.
    private static readonly byte[] Png = Convert.FromBase64String(
        "iVBORw0KGgoAAAANSUhEUgAAAAEAAAABCAYAAAAfFcSJAAAADUlEQVR4nGNgYGD4DwABBAEAwS2OUAAAAABJRU5ErkJggg==");

    [Fact]
    public async Task WithoutBranding_TheProductIsShown_AndTheFilesAreEmpty()
    {
        using var factory = new MkitsWebApplicationFactory();
        using var client = factory.CreateClient();

        var page = await client.GetStringAsync(new Uri("/", UriKind.Relative));
        Assert.Contains("MKITS<span>SupportSuite</span>", page, StringComparison.Ordinal);
        Assert.DoesNotContain(BrandingEndpoints.StylesheetPath, page, StringComparison.Ordinal);

        Assert.Equal(HttpStatusCode.NotFound, (await client.GetAsync(new Uri(BrandingEndpoints.LogoPath, UriKind.Relative))).StatusCode);
        Assert.Equal(string.Empty, await client.GetStringAsync(new Uri(BrandingEndpoints.StylesheetPath, UriKind.Relative)));
    }

    [Fact]
    public async Task Branding_AppearsInHeaderPortalAndFiles()
    {
        using var factory = new MkitsWebApplicationFactory
        {
            Settings = new Dictionary<string, string>
            {
                ["Mkits:Branding:OrganizationName"] = "Contoso <IT>",
                ["Mkits:Branding:LogoFile"] = "logo.png",
                ["Mkits:Branding:AccentColor"] = "#112233",
                ["Mkits:Branding:PortalText"] = "Questions? Call 0123 456789.",
            },
        };
        Directory.CreateDirectory(Path.Combine(factory.DataDirectory, "branding"));
        await File.WriteAllBytesAsync(Path.Combine(factory.DataDirectory, "branding", "logo.png"), Png);
        using var client = factory.CreateClient();

        var page = await client.GetStringAsync(new Uri("/", UriKind.Relative));
        Assert.Contains("Contoso &lt;IT&gt;", page, StringComparison.Ordinal); // encoded, never markup
        Assert.Contains("Questions? Call 0123 456789.", page, StringComparison.Ordinal);
        Assert.Contains($"href=\"{BrandingEndpoints.StylesheetPath}\"", page, StringComparison.Ordinal);
        Assert.Contains($"src=\"{BrandingEndpoints.LogoPath}\"", page, StringComparison.Ordinal);
        Assert.DoesNotContain("MKITS<span>SupportSuite</span>", page, StringComparison.Ordinal);

        var logo = await client.GetAsync(new Uri(BrandingEndpoints.LogoPath, UriKind.Relative));
        Assert.Equal("image/png", logo.Content.Headers.ContentType?.MediaType);
        Assert.Equal(Png, await logo.Content.ReadAsByteArrayAsync());

        var css = await client.GetStringAsync(new Uri(BrandingEndpoints.StylesheetPath, UriKind.Relative));
        Assert.Contains("--primary: #112233; --primary-text: #ffffff;", css, StringComparison.Ordinal);
        Assert.Contains("prefers-color-scheme: dark", css, StringComparison.Ordinal);
    }

    [Theory]
    [InlineData("Mkits:Branding:AccentColor", "red")]
    [InlineData("Mkits:Branding:AccentColor", "#12345")]
    [InlineData("Mkits:Branding:LogoFile", "../mkits.db")]
    [InlineData("Mkits:Branding:LogoFile", "missing.png")]
    [InlineData("Mkits:Branding:LogoFile", "logo.svg")]
    public void InvalidBranding_StopsTheServerAtStartup(string key, string value)
    {
        using var factory = new MkitsWebApplicationFactory { Settings = new Dictionary<string, string> { [key] = value } };
        Directory.CreateDirectory(Path.Combine(factory.DataDirectory, "branding"));
        File.WriteAllText(Path.Combine(factory.DataDirectory, "branding", "logo.svg"), "<svg xmlns=\"http://www.w3.org/2000/svg\"><script>alert(1)</script></svg>");

        var error = Record.Exception(() => factory.CreateClient());

        Assert.NotNull(error);
        Assert.Contains(key.Split(':')[^1], error.ToString(), StringComparison.Ordinal);
    }

    [Fact]
    public void Validator_AcceptsAPlainLogoFileAndLimitsTheTexts()
    {
        using var factory = new MkitsWebApplicationFactory();
        var validator = factory.Services.GetRequiredService<BrandingOptionsValidator>();
        Directory.CreateDirectory(Path.Combine(factory.DataDirectory, "branding"));
        File.WriteAllBytes(Path.Combine(factory.DataDirectory, "branding", "logo.png"), Png);

        Assert.True(validator.Validate(null, new BrandingOptions { LogoFile = "logo.png", AccentColor = "#0B5CAD" }).Succeeded);
        Assert.False(validator.Validate(null, new BrandingOptions { OrganizationName = new string('x', BrandingOptionsValidator.MaxNameLength + 1) }).Succeeded);
        Assert.False(validator.Validate(null, new BrandingOptions { OrganizationName = "Line\nbreak" }).Succeeded);
        Assert.False(validator.Validate(null, new BrandingOptions { PortalText = new string('x', BrandingOptionsValidator.MaxPortalTextLength + 1) }).Succeeded);
    }

    [Theory]
    [InlineData(new byte[] { 0x89, 0x50, 0x4E, 0x47, 0x0D, 0x0A, 0x1A, 0x0A, 0, 0, 0, 0 }, "image/png")]
    [InlineData(new byte[] { 0xFF, 0xD8, 0xFF, 0xE0 }, "image/jpeg")]
    [InlineData(new byte[] { 0x52, 0x49, 0x46, 0x46, 1, 2, 3, 4, 0x57, 0x45, 0x42, 0x50 }, "image/webp")]
    [InlineData(new byte[] { 0x3C, 0x73, 0x76, 0x67 }, null)] // "<svg"
    [InlineData(new byte[] { 0x47, 0x49, 0x46, 0x38 }, null)] // GIF
    public void ContentType_ComesFromTheFirstBytes(byte[] data, string? expected) =>
        Assert.Equal(expected, BrandingOptionsValidator.ContentTypeOf(data));

    [Theory]
    [InlineData("#FFFF00", "#0b1420")] // light accent: dark text on buttons
    [InlineData("#0B5CAD", "#ffffff")] // dark accent: white text
    public void Css_PicksAReadableButtonText(string accent, string text) =>
        Assert.Contains($"--primary-text: {text};", SiteBranding.BuildCss(accent).Split('\n')[0], StringComparison.Ordinal);
}
