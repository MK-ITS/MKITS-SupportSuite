// SPDX-License-Identifier: AGPL-3.0-only
// Copyright (C) MK-ITSolutions and contributors

using System.Net;
using Microsoft.AspNetCore.Identity;
using Microsoft.Extensions.DependencyInjection;
using MKITS.SupportSuite.Server.Features.Identity;
using MKITS.SupportSuite.Server.Infrastructure.ErrorPages;
using MKITS.SupportSuite.Server.Infrastructure.Security;
using MKITS.SupportSuite.Server.Tests.TestSupport;

namespace MKITS.SupportSuite.Server.Tests.Infrastructure;

public sealed class ErrorPageTests
{
    private const string BrowserAccept = "text/html,application/xhtml+xml,application/xml;q=0.9,*/*;q=0.8";

    [Theory]
    [InlineData("en", "Page not found")]
    [InlineData("de", "Seite nicht gefunden")]
    public async Task UnknownPage_InABrowser_ShowsAPageInItsLanguage(string language, string title)
    {
        using var factory = new MkitsWebApplicationFactory();
        using var client = factory.CreateClient();
        client.DefaultRequestHeaders.Accept.ParseAdd(BrowserAccept);
        client.DefaultRequestHeaders.AcceptLanguage.ParseAdd(language);

        using var response = await client.GetAsync(new Uri("/does-not-exist", UriKind.Relative));
        var html = await response.Content.ReadAsStringAsync();
        using var stylesheet = await client.GetAsync(new Uri("/css/app.css", UriKind.Relative));

        Assert.Equal(HttpStatusCode.NotFound, response.StatusCode);
        Assert.Equal("text/html", response.Content.Headers.ContentType?.MediaType);
        Assert.Contains($"<html lang=\"{language}\">", html, StringComparison.Ordinal);
        Assert.Contains($"<h1>{title}</h1>", html, StringComparison.Ordinal);
        Assert.Contains("href=\"/css/app.css\"", html, StringComparison.Ordinal);
        Assert.Equal(HttpStatusCode.OK, stylesheet.StatusCode);
    }

    [Fact]
    public async Task UnknownPath_ForAnApiClient_StaysJson()
    {
        using var factory = new MkitsWebApplicationFactory();
        using var client = factory.CreateClient();

        using var response = await client.GetAsync(new Uri("/does-not-exist", UriKind.Relative));

        Assert.Equal(HttpStatusCode.NotFound, response.StatusCode);
        Assert.Equal("application/problem+json", response.Content.Headers.ContentType?.MediaType);
    }

    [Fact]
    public async Task TooManySubmissions_InABrowser_SayToWait_WithSecurityHeaders()
    {
        using var factory = new MkitsWebApplicationFactory { Settings = new Dictionary<string, string> { ["Mkits:RateLimits:AuthPerMinute"] = "1" } };
        using var client = factory.CreateClient();
        client.DefaultRequestHeaders.Accept.ParseAdd(BrowserAccept);

        using (await SubmitCodeAsync(client))
        {
        }

        using var limited = await SubmitCodeAsync(client);

        Assert.Equal(HttpStatusCode.TooManyRequests, limited.StatusCode);
        Assert.Contains("Please wait a minute", await limited.Content.ReadAsStringAsync(), StringComparison.Ordinal);
        Assert.Equal("60", limited.Headers.GetValues("Retry-After").Single());
        Assert.Equal(SecurityHeadersMiddleware.ContentSecurityPolicy, limited.Headers.GetValues("Content-Security-Policy").Single());
    }

    [Fact]
    public async Task UnexpectedError_InABrowser_ShowsAPageWithoutDetails()
    {
        using var factory = new MkitsWebApplicationFactory();
        using var client = factory.CreateClient();
        client.DefaultRequestHeaders.Accept.ParseAdd(BrowserAccept);
        await using (var scope = factory.Services.CreateAsyncScope())
        {
            var roles = scope.ServiceProvider.GetRequiredService<RoleManager<IdentityRole<Guid>>>();
            Assert.True((await roles.DeleteAsync((await roles.FindByNameAsync(Roles.Admin))!)).Succeeded); // the setup page throws
        }

        using var response = await HtmlForms.SubmitAsync(client, "/setup", "setup", new Dictionary<string, string>
        {
            ["Input.Token"] = factory.Services.GetRequiredService<SetupTokenService>().CurrentToken!,
            ["Input.UserName"] = "admin",
            ["Input.Email"] = "admin@example.test",
            ["Input.DisplayName"] = "Admin",
            ["Input.Password"] = "correct horse battery staple",
            ["Input.ConfirmPassword"] = "correct horse battery staple",
        });
        var html = await response.Content.ReadAsStringAsync();

        Assert.Equal(HttpStatusCode.InternalServerError, response.StatusCode);
        Assert.Contains("That did not work", html, StringComparison.Ordinal);
        Assert.DoesNotContain("Exception", html, StringComparison.Ordinal);
    }

    [Theory]
    [InlineData(400, "ErrorPage_BadRequest")]
    [InlineData(403, "ErrorPage_Other")]
    [InlineData(404, "ErrorPage_NotFound")]
    [InlineData(429, "ErrorPage_TooManyRequests")]
    [InlineData(500, "ErrorPage_Other")]
    public void TextKey_KnownAndOtherStatusCodes(int statusCode, string expected) =>
        Assert.Equal(expected, BrowserErrorPageWriter.TextKey(statusCode));

    private static async Task<HttpResponseMessage> SubmitCodeAsync(HttpClient client)
    {
        using var content = new FormUrlEncodedContent([]);
        return await HtmlForms.SendAsync(client, HttpMethod.Post, "/portal/code", "203.0.113.9", content);
    }
}
