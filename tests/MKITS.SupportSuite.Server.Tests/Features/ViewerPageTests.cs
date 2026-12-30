// SPDX-License-Identifier: AGPL-3.0-only
// Copyright (C) MK-ITSolutions and contributors

using System.Net;
using System.Reflection;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.Extensions.Localization;
using MKITS.SupportSuite.Common.Protocol;
using MKITS.SupportSuite.Server.Features.Relay;
using MKITS.SupportSuite.Server.Features.Sessions;
using MKITS.SupportSuite.Server.Tests.TestSupport;

namespace MKITS.SupportSuite.Server.Tests.Features;

public sealed class ViewerPageTests
{
    [Fact]
    public void Render_EncodesValues_AndHasNoInlineScript()
    {
        var html = ViewerPage.Render(Guid.Parse("0192f0c4-1c2d-7a3b-8000-000000000001"), "tick\"et<>", "</script><script>alert(1)</script>", new KeyLocalizer());

        Assert.Contains("data-ticket=\"tick&quot;et&lt;&gt;\"", html, StringComparison.Ordinal);
        Assert.DoesNotContain("<script>alert", html, StringComparison.Ordinal);
        Assert.Contains("<script type=\"module\" src=\"/viewer/viewer.js\"></script>", html, StringComparison.Ordinal);

        // Only two script elements: the JSON data block (not executed) and the module.
        Assert.Equal(2, html.Split("<script", StringSplitOptions.None).Length - 1);
        Assert.Contains("<script type=\"application/json\" id=\"viewer-texts\">", html, StringComparison.Ordinal);
    }

    [Fact]
    public void Render_TextsBlock_ContainsAllKeys()
    {
        var html = ViewerPage.Render(Guid.NewGuid(), "t", "Sam", new KeyLocalizer());

        Assert.All(ViewerPage.TextKeys, key => Assert.Contains($"\"{key}\"", html, StringComparison.Ordinal));
    }

    [Fact]
    public void TextKeys_CoverEveryErrorAViewerCanReceive()
    {
        // Codes only an agent receives (session codes, its own reconnect, recording) need no viewer text.
        string[] agentOnly = [ErrorCodes.CodeInvalid, ErrorCodes.CodeExpired, ErrorCodes.CodeUsed, ErrorCodes.Superseded, ErrorCodes.RecordingUnsupported];
        var codes = typeof(ErrorCodes).GetFields(BindingFlags.Public | BindingFlags.Static)
            .Where(f => f.IsLiteral)
            .Select(f => (string)f.GetRawConstantValue()!)
            .Except(agentOnly);

        Assert.All(codes, code => Assert.Contains("Viewer_Error_" + code, ViewerPage.TextKeys));
        Assert.Contains("Viewer_Error_Generic", ViewerPage.TextKeys); // for codes of a newer server
    }

    [Fact]
    public void Render_SessionLabel_LeadsTheTitle_Encoded()
    {
        Assert.Contains("<title>Viewer_Title</title>", ViewerPage.Render(Guid.NewGuid(), "t", "Sam", new KeyLocalizer()), StringComparison.Ordinal);

        var html = ViewerPage.Render(Guid.NewGuid(), "t", "Sam", new KeyLocalizer(), sessionLabel: "</title><script>x</script>");
        Assert.Contains("<title>&lt;/title&gt;&lt;script&gt;x&lt;/script&gt; – Viewer_Title</title>", html, StringComparison.Ordinal);
    }

    [Fact]
    public void SessionLabel_PrefersTheCustomerLabel_ThenTheComputerName_AndClips()
    {
        var id = Guid.NewGuid();
        Assert.Null(ViewerPage.SessionLabel(null));
        Assert.Equal("Ms Smith", ViewerPage.SessionLabel(new SessionFacts(id, SessionKind.AdHoc, SessionStatus.Active, id, "PC-42", CustomerLabel: " Ms Smith ")));
        Assert.Equal("PC-42", ViewerPage.SessionLabel(new SessionFacts(id, SessionKind.AdHoc, SessionStatus.Active, id, "PC-42", CustomerLabel: "  ")));
        Assert.Null(ViewerPage.SessionLabel(new SessionFacts(id, SessionKind.AdHoc, SessionStatus.WaitingForViewer, id, null)));
        Assert.Equal(new string('x', 59) + "…", ViewerPage.SessionLabel(new SessionFacts(id, SessionKind.AdHoc, SessionStatus.Active, id, new string('x', 80))));
        Assert.Equal(new string('x', 58) + "…", ViewerPage.SessionLabel(new SessionFacts(id, SessionKind.AdHoc, SessionStatus.Active, id, new string('x', 58) + "\U0001F600yy"))); // the pair is not split
    }

    [Fact]
    public void Render_TimeLeft_IsGivenInMilliseconds_ForTheEndWarnings()
    {
        Assert.DoesNotContain("data-ends-in-ms", ViewerPage.Render(Guid.NewGuid(), "t", "Sam", new KeyLocalizer()), StringComparison.Ordinal);

        var html = ViewerPage.Render(Guid.NewGuid(), "t", "Sam", new KeyLocalizer(), endsIn: TimeSpan.FromMinutes(90));
        Assert.Contains("data-ends-in-ms=\"5400000\"", html, StringComparison.Ordinal);
    }

    [Fact]
    public void EndsIn_CountsFromCreation_AndNeverGoesBelowZero()
    {
        var created = new DateTimeOffset(2026, 12, 30, 8, 0, 0, TimeSpan.Zero);

        Assert.Equal(TimeSpan.FromHours(6), ViewerPage.EndsIn(created, TimeSpan.FromHours(8), created.AddHours(2)));
        Assert.Equal(TimeSpan.Zero, ViewerPage.EndsIn(created, TimeSpan.FromHours(8), created.AddHours(9)));
    }

    [Fact]
    public void Render_DeviceKey_OnlyForPermanentSessions()
    {
        Assert.DoesNotContain("data-device-key", ViewerPage.Render(Guid.NewGuid(), "t", "Sam", new KeyLocalizer()), StringComparison.Ordinal);

        var html = ViewerPage.Render(Guid.NewGuid(), "t", "Sam", new KeyLocalizer(), [1, 2, 251]);
        Assert.Contains("data-device-key=\"AQL7\"", html, StringComparison.Ordinal);
    }

    [Fact]
    public void ContentSecurityPolicy_KeepsScriptsSameOrigin()
    {
        var directives = ViewerPage.ContentSecurityPolicy.Split(';', StringSplitOptions.TrimEntries);

        Assert.Contains("script-src 'self'", directives);
        Assert.Contains("object-src 'none'", directives);
        Assert.Contains("frame-ancestors 'none'", directives);
    }

    [Theory]
    [InlineData("view")]
    [InlineData("app")]
    [InlineData("ticket")]
    public async Task Anonymous_IsRedirectedToLogin(string page)
    {
        using var factory = new MkitsWebApplicationFactory();
        using var client = factory.CreateClient(new WebApplicationFactoryClientOptions { AllowAutoRedirect = false });

        using var response = await client.GetAsync(new Uri($"/sessions/{Guid.NewGuid()}/{page}", UriKind.Relative));

        Assert.Equal(HttpStatusCode.Redirect, response.StatusCode);
        Assert.Contains("/account/login", HtmlForms.RedirectTarget(response), StringComparison.Ordinal);
    }

    private sealed class KeyLocalizer : IStringLocalizer
    {
        public LocalizedString this[string name] => new(name, name);

        public LocalizedString this[string name, params object[] arguments] => new(name, name);

        public IEnumerable<LocalizedString> GetAllStrings(bool includeParentCultures) => [];
    }
}
