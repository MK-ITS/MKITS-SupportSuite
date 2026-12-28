// SPDX-License-Identifier: AGPL-3.0-only
// Copyright (C) MK-ITSolutions and contributors

using System.Net;
using Microsoft.Extensions.DependencyInjection;
using MKITS.SupportSuite.Server.Features.IpBans;

namespace MKITS.SupportSuite.Server.Tests.Features;

public sealed class IpBanMiddlewareTests(MkitsWebApplicationFactory factory)
    : IClassFixture<MkitsWebApplicationFactory>
{
    [Fact]
    public async Task BannedNetwork_GetsBare403_OthersPass() // without Accept: text/html (agents, API calls)
    {
        using var client = factory.CreateClient();
        var service = factory.Services.GetRequiredService<IpBanService>();
        await service.CreateBanAsync("198.51.100.0/24", "test", TimeSpan.FromHours(1), createdByUserId: null);

        using var banned = await GetHealthAsync(client, "198.51.100.42");
        using var other = await GetHealthAsync(client, "203.0.113.1");

        Assert.Equal(HttpStatusCode.Forbidden, banned.StatusCode);
        Assert.Empty(await banned.Content.ReadAsStringAsync());
        Assert.Equal(HttpStatusCode.OK, other.StatusCode);
    }

    [Fact]
    public async Task BannedBrowser_GetsAPageWithItsAddress_InItsLanguage()
    {
        using var client = factory.CreateClient();
        var service = factory.Services.GetRequiredService<IpBanService>();
        await service.CreateBanAsync("198.51.100.0/24", "secret reason", TimeSpan.FromHours(1), createdByUserId: null);

        using var request = new HttpRequestMessage(HttpMethod.Get, new Uri("/", UriKind.Relative));
        request.Headers.Add(MkitsWebApplicationFactory.TestRemoteIpHeader, "198.51.100.43");
        request.Headers.Add("Accept", "text/html,application/xhtml+xml");
        request.Headers.Add("Accept-Language", "fr;q=0.9, de-DE;q=0.8, en;q=0.5");
        using var response = await client.SendAsync(request);
        var page = await response.Content.ReadAsStringAsync();

        Assert.Equal(HttpStatusCode.Forbidden, response.StatusCode);
        Assert.Equal("text/html", response.Content.Headers.ContentType?.MediaType);
        Assert.Contains("198.51.100.43", page, StringComparison.Ordinal);
        Assert.Contains("Zugriff gesperrt", page, StringComparison.Ordinal);
        Assert.DoesNotContain("secret reason", page, StringComparison.Ordinal); // no ban details
    }

    [Theory]
    [InlineData("", "en")]
    [InlineData("de-DE,de;q=0.9,en;q=0.8", "de")]
    [InlineData("en-US,en;q=0.9,de;q=0.8", "en")]
    [InlineData("fr-FR, de;q=0.5", "de")]
    [InlineData("de;q=0, en;q=0.1", "en")]
    [InlineData("not a header", "en")]
    public void CultureFor_TakesTheFirstSupportedLanguage(string acceptLanguage, string expected) =>
        Assert.Equal(expected, IpBanMiddleware.CultureFor(acceptLanguage).Name);

    [Theory]
    [InlineData("text/html,application/xhtml+xml,*/*;q=0.8", true)]
    [InlineData("TEXT/HTML", true)]
    [InlineData("text/html;q=0, application/json", false)] // explicitly refused
    [InlineData("application/json", false)]
    [InlineData("text/htmlx", false)]
    [InlineData("", false)]
    public void AcceptsHtml_OnlyWithAcceptedTextHtml(string accept, bool expected) =>
        Assert.Equal(expected, IpBanMiddleware.AcceptsHtml(accept));

    [Fact]
    public async Task ForwardedForHeader_FromUntrustedClient_IsIgnored()
    {
        using var client = factory.CreateClient();
        var service = factory.Services.GetRequiredService<IpBanService>();
        await service.CreateBanAsync("192.0.2.66", "test", TimeSpan.FromHours(1), createdByUserId: null);

        // A banned client must not escape by sending its own X-Forwarded-For.
        using var request = new HttpRequestMessage(HttpMethod.Get, new Uri("/health", UriKind.Relative));
        request.Headers.Add(MkitsWebApplicationFactory.TestRemoteIpHeader, "192.0.2.66");
        request.Headers.Add("X-Forwarded-For", "203.0.113.200");
        using var response = await client.SendAsync(request);

        Assert.Equal(HttpStatusCode.Forbidden, response.StatusCode);
    }

    private static async Task<HttpResponseMessage> GetHealthAsync(HttpClient client, string remoteIp)
    {
        using var request = new HttpRequestMessage(HttpMethod.Get, new Uri("/health", UriKind.Relative));
        request.Headers.Add(MkitsWebApplicationFactory.TestRemoteIpHeader, remoteIp);
        return await client.SendAsync(request);
    }
}
