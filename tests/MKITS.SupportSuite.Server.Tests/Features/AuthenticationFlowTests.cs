// SPDX-License-Identifier: AGPL-3.0-only
// Copyright (C) MK-ITSolutions and contributors

using System.Net;
using Microsoft.AspNetCore.Identity;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using MKITS.SupportSuite.Common.Viewer;
using MKITS.SupportSuite.Server.Features.Audit;
using MKITS.SupportSuite.Server.Features.Identity;
using MKITS.SupportSuite.Server.Features.Recordings;
using MKITS.SupportSuite.Server.Features.Sessions;
using MKITS.SupportSuite.Server.Infrastructure.Data;
using MKITS.SupportSuite.Server.Tests.TestSupport;

namespace MKITS.SupportSuite.Server.Tests.Features;

/// <summary>
/// End-to-end tests of the authentication flows through the real server pipeline (forms, cookies, antiforgery).
/// Each test uses its own server instance, because setup state is global.
/// </summary>
public sealed class AuthenticationFlowTests
{
    private const string AdminUser = "admin";
    private const string AdminPassword = "correct horse battery staple";

    [Fact]
    public async Task Setup_WithoutAdmin_ShowsForm_AndLoginRedirectsToSetup()
    {
        using var factory = new MkitsWebApplicationFactory();
        using var client = CreateClient(factory);

        using var setup = await client.GetAsync(new Uri("/setup", UriKind.Relative));
        using var login = await client.GetAsync(new Uri("/account/login", UriKind.Relative));

        Assert.Equal(HttpStatusCode.OK, setup.StatusCode);
        Assert.Contains("name=\"Input.Token\"", await setup.Content.ReadAsStringAsync(), StringComparison.Ordinal);
        Assert.Equal(HttpStatusCode.Redirect, login.StatusCode);
        Assert.Equal("/setup", HtmlForms.RedirectTarget(login));
    }

    [Fact]
    public async Task Setup_WrongToken_ShowsError_AndBansAfterFiveAttempts()
    {
        using var factory = new MkitsWebApplicationFactory();
        using var client = CreateClient(factory);
        const string ip = "198.51.100.7";

        for (var i = 0; i < 5; i++)
        {
            using var response = await HtmlForms.SubmitAsync(client, "/setup", "setup", SetupFields("WRONG-TOKEN"), ip);
            Assert.Equal(HttpStatusCode.OK, response.StatusCode);
            Assert.Contains("The setup token is invalid.", await response.Content.ReadAsStringAsync(), StringComparison.Ordinal);
        }

        using var banned = await HtmlForms.SendAsync(client, HttpMethod.Get, "/setup", ip, content: null);
        Assert.Equal(HttpStatusCode.Forbidden, banned.StatusCode);
    }

    [Fact]
    public async Task Setup_CorrectToken_CreatesAdmin_AndSetupDisappears()
    {
        using var factory = new MkitsWebApplicationFactory();
        using var client = CreateClient(factory);

        using var response = await CompleteSetupAsync(factory, client);

        Assert.Equal(HttpStatusCode.Redirect, response.StatusCode);
        Assert.Equal("/account/login?setup=done", HtmlForms.RedirectTarget(response));

        using var again = await client.GetAsync(new Uri("/setup", UriKind.Relative));
        Assert.Equal(HttpStatusCode.NotFound, again.StatusCode);

        await using var scope = factory.Services.CreateAsyncScope();
        var users = scope.ServiceProvider.GetRequiredService<UserManager<MkitsUser>>();
        var admin = await users.FindByNameAsync(AdminUser);
        Assert.NotNull(admin);
        Assert.True(await users.IsInRoleAsync(admin, Roles.Admin));
    }

    [Fact]
    public async Task Setup_AdminRoleCannotBeAssigned_LeavesNoUserBehind_SoTheSameNameWorksNextTime()
    {
        using var factory = new MkitsWebApplicationFactory();
        using var client = CreateClient(factory);
        await using (var scope = factory.Services.CreateAsyncScope())
        {
            var roles = scope.ServiceProvider.GetRequiredService<RoleManager<IdentityRole<Guid>>>();
            Assert.True((await roles.DeleteAsync((await roles.FindByNameAsync(Roles.Admin))!)).Succeeded); // e.g. the database failed here
        }

        try
        {
            using var failed = await CompleteSetupAsync(factory, client);
            Assert.NotEqual(HttpStatusCode.Redirect, failed.StatusCode);
        }
        catch (InvalidOperationException)
        {
            // The test server may pass the page's exception on ("role does not exist").
        }

        await using (var scope = factory.Services.CreateAsyncScope())
        {
            Assert.Null(await scope.ServiceProvider.GetRequiredService<UserManager<MkitsUser>>().FindByNameAsync(AdminUser));
            Assert.True((await scope.ServiceProvider.GetRequiredService<RoleManager<IdentityRole<Guid>>>().CreateAsync(new IdentityRole<Guid>(Roles.Admin))).Succeeded);
        }

        using var retried = await CompleteSetupAsync(factory, client);
        Assert.Equal("/account/login?setup=done", HtmlForms.RedirectTarget(retried));
    }

    [Fact]
    public async Task Login_WrongPassword_ShowsGenericError_AndIsAudited()
    {
        using var factory = new MkitsWebApplicationFactory();
        using var client = CreateClient(factory);
        using (await CompleteSetupAsync(factory, client))
        {
        }

        using var response = await LoginAsync(client, AdminUser, "wrong password!");

        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        Assert.Contains("Invalid user name or password.", await response.Content.ReadAsStringAsync(), StringComparison.Ordinal);

        await using var db = await factory.Services.GetRequiredService<IDbContextFactory<MkitsDbContext>>().CreateDbContextAsync();
        Assert.True(await db.AuditEvents.AnyAsync(e => e.EventType == AuditEventTypes.LoginFailed));
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task UserWithoutTwoFactor_IsSentToSetup_AndDenied_OnlyWhenRequired(bool required)
    {
        using var factory = new MkitsWebApplicationFactory
        {
            Settings = new Dictionary<string, string> { ["Mkits:Security:RequireTwoFactorForUsers"] = required ? "true" : "false" },
        };
        using var client = CreateClient(factory);
        using (await CompleteSetupAsync(factory, client))
        {
        }

        await using (var scope = factory.Services.CreateAsyncScope())
        {
            var users = scope.ServiceProvider.GetRequiredService<UserManager<MkitsUser>>();
            var user = new MkitsUser { UserName = "sam", Email = "sam@example.test", DisplayName = "Sam" };
            Assert.True((await users.CreateAsync(user, AdminPassword)).Succeeded);
            Assert.True((await users.AddToRoleAsync(user, Roles.User)).Succeeded);
        }

        using var login = await LoginAsync(client, "sam", AdminPassword);
        using var sessions = await client.GetAsync(new Uri("/sessions", UriKind.Relative));
        using var denied = await client.GetAsync(new Uri("/account/access-denied", UriKind.Relative));

        // The set-up hint only where 2FA is what is missing (without the requirement, a User denied an Admin page gets none).
        Assert.Equal(required, (await denied.Content.ReadAsStringAsync()).Contains("href=\"/account/manage/two-factor\"", StringComparison.Ordinal));

        Assert.Equal(HttpStatusCode.Redirect, login.StatusCode);
        if (required)
        {
            Assert.Equal("/account/manage/two-factor?required=true", HtmlForms.RedirectTarget(login));
            Assert.Equal(HttpStatusCode.Redirect, sessions.StatusCode);
            Assert.Contains("/account/access-denied", HtmlForms.RedirectTarget(sessions), StringComparison.Ordinal);
        }
        else
        {
            Assert.NotEqual("/account/manage/two-factor?required=true", HtmlForms.RedirectTarget(login));
            Assert.Equal(HttpStatusCode.OK, sessions.StatusCode);
        }
    }

    [Fact]
    public async Task NewRecoveryCodes_NeedACurrentCode_AndAWrongCurrentPasswordCountsAsAFailedLogin()
    {
        using var factory = new MkitsWebApplicationFactory();
        using var client = CreateClient(factory);
        using (await CompleteSetupAsync(factory, client))
        {
        }

        using (await LoginAsync(client, AdminUser, AdminPassword))
        {
        }

        using (await client.GetAsync(new Uri("/account/manage/two-factor", UriKind.Relative)))
        {
        }

        string key;
        await using (var scope = factory.Services.CreateAsyncScope())
        {
            var users = scope.ServiceProvider.GetRequiredService<UserManager<MkitsUser>>();
            key = (await users.GetAuthenticatorKeyAsync((await users.FindByNameAsync(AdminUser))!))!;
        }

        var now = DateTimeOffset.UtcNow;
        using (await HtmlForms.SubmitAsync(client, "/account/manage/two-factor", "verify", new Dictionary<string, string> { ["Verify.Code"] = Totp.Compute(key, now) }))
        {
        }

        // An open browser or a stolen cookie alone cannot mint a new second factor.
        using var refused = await HtmlForms.SubmitAsync(
            client, "/account/manage/two-factor", "regenerate", new Dictionary<string, string> { ["Regenerate.Code"] = "123" });
        var refusedHtml = await refused.Content.ReadAsStringAsync();
        Assert.Contains("The code is invalid", refusedHtml, StringComparison.Ordinal);
        Assert.DoesNotContain("class=\"recovery-codes\"", refusedHtml, StringComparison.Ordinal);
        Assert.Equal(1, await FailedCountAsync(factory));

        // With the current code (each code works once: the next one), new codes are shown and the count is reset.
        using var regenerated = await HtmlForms.SubmitAsync(
            client, "/account/manage/two-factor", "regenerate", new Dictionary<string, string> { ["Regenerate.Code"] = Totp.Compute(key, now.AddSeconds(30)) });
        Assert.Contains("class=\"recovery-codes\"", await regenerated.Content.ReadAsStringAsync(), StringComparison.Ordinal);
        Assert.Equal(0, await FailedCountAsync(factory));

        // Guessing the current password on the account page counts like a failed login.
        using var wrongPassword = await HtmlForms.SubmitAsync(
            client, "/account/manage", "password",
            new Dictionary<string, string> { ["Password.Current"] = "not the password", ["Password.New"] = "another long passphrase", ["Password.Confirm"] = "another long passphrase" });
        Assert.Equal(HttpStatusCode.OK, wrongPassword.StatusCode);
        Assert.Equal(1, await FailedCountAsync(factory));

        // A locked-out account is refused without counting: attempts cannot keep extending the lockout.
        DateTimeOffset? lockedUntil;
        await using (var scope = factory.Services.CreateAsyncScope())
        {
            var users = scope.ServiceProvider.GetRequiredService<UserManager<MkitsUser>>();
            var admin = (await users.FindByNameAsync(AdminUser))!;
            await users.SetLockoutEndDateAsync(admin, DateTimeOffset.UtcNow.AddMinutes(5));
            lockedUntil = await users.GetLockoutEndDateAsync(admin);
        }

        using (await HtmlForms.SubmitAsync(client, "/account/manage", "password", new Dictionary<string, string> { ["Password.Current"] = "again wrong", ["Password.New"] = "another long passphrase", ["Password.Confirm"] = "another long passphrase" }))
        using (await HtmlForms.SubmitAsync(client, "/account/manage/two-factor", "regenerate", new Dictionary<string, string> { ["Regenerate.Code"] = "123" }))
        {
        }

        await using (var scope = factory.Services.CreateAsyncScope())
        {
            var users = scope.ServiceProvider.GetRequiredService<UserManager<MkitsUser>>();
            var admin = (await users.FindByNameAsync(AdminUser))!;
            Assert.Equal(1, await users.GetAccessFailedCountAsync(admin));
            Assert.Equal(lockedUntil, await users.GetLockoutEndDateAsync(admin));
        }
    }

    private static async Task<int> FailedCountAsync(MkitsWebApplicationFactory factory)
    {
        await using var scope = factory.Services.CreateAsyncScope();
        var users = scope.ServiceProvider.GetRequiredService<UserManager<MkitsUser>>();
        return await users.GetAccessFailedCountAsync((await users.FindByNameAsync(AdminUser))!);
    }

    [Fact]
    public async Task AdminWithoutTwoFactor_IsSentToSetup_AndAdminPagesAreDenied_UntilTotpIsEnabled()
    {
        using var factory = new MkitsWebApplicationFactory();
        using var client = CreateClient(factory);
        using (await CompleteSetupAsync(factory, client))
        {
        }

        // 1. Password login of an Admin without 2FA → forced to the 2FA set-up page.
        using var login = await LoginAsync(client, AdminUser, AdminPassword);
        Assert.Equal(HttpStatusCode.Redirect, login.StatusCode);
        Assert.Equal("/account/manage/two-factor?required=true", HtmlForms.RedirectTarget(login));

        // 2. Admin pages are denied without 2FA.
        using var denied = await client.GetAsync(new Uri("/admin/users", UriKind.Relative));
        Assert.Equal(HttpStatusCode.Redirect, denied.StatusCode);
        Assert.Contains("/account/access-denied", HtmlForms.RedirectTarget(denied), StringComparison.Ordinal);

        // 3. Enable TOTP with a code computed like an authenticator app.
        using (await client.GetAsync(new Uri("/account/manage/two-factor", UriKind.Relative)))
        {
        }

        string key;
        await using (var scope = factory.Services.CreateAsyncScope())
        {
            var users = scope.ServiceProvider.GetRequiredService<UserManager<MkitsUser>>();
            key = (await users.GetAuthenticatorKeyAsync((await users.FindByNameAsync(AdminUser))!))!;
        }

        using var enable = await HtmlForms.SubmitAsync(
            client, "/account/manage/two-factor", "verify",
            new Dictionary<string, string> { ["Verify.Code"] = Totp.Compute(key, DateTimeOffset.UtcNow) });
        var enableHtml = await enable.Content.ReadAsStringAsync();
        Assert.Equal(HttpStatusCode.OK, enable.StatusCode);
        Assert.Contains("Recovery codes", enableHtml, StringComparison.Ordinal);

        // 4. Now the admin page is accessible.
        using var users2 = await client.GetAsync(new Uri("/admin/users", UriKind.Relative));
        Assert.Equal(HttpStatusCode.OK, users2.StatusCode);
        Assert.Contains(AdminUser, await users2.Content.ReadAsStringAsync(), StringComparison.Ordinal);

        using var devices = await client.GetAsync(new Uri("/admin/devices", UriKind.Relative));
        Assert.Equal(HttpStatusCode.OK, devices.StatusCode);
        Assert.Contains("Permanent devices", await devices.Content.ReadAsStringAsync(), StringComparison.Ordinal);

        // 5. The supporter page is accessible as well.
        using var sessions = await client.GetAsync(new Uri("/sessions", UriKind.Relative));
        Assert.Equal(HttpStatusCode.OK, sessions.StatusCode);
        Assert.Contains("Support sessions", await sessions.Content.ReadAsStringAsync(), StringComparison.Ordinal);

        // 6. CSV export of the audit log, filtered; the export is audited itself.
        using var export = await client.GetAsync(new Uri("/admin/audit/export.csv?type=auth.&text=", UriKind.Relative));
        var csv = await export.Content.ReadAsStringAsync();
        Assert.Equal(HttpStatusCode.OK, export.StatusCode);
        Assert.Equal("text/csv", export.Content.Headers.ContentType?.MediaType);
        Assert.StartsWith("attachment", export.Content.Headers.ContentDisposition?.ToString(), StringComparison.Ordinal);
        Assert.StartsWith(AuditCsv.Header + "\r\n", csv, StringComparison.Ordinal);
        Assert.Contains(",auth.login_succeeded,User,", csv, StringComparison.Ordinal);
        Assert.Contains("," + AdminUser + ",", csv, StringComparison.Ordinal); // actor name resolved
        Assert.DoesNotContain("user.created", csv, StringComparison.Ordinal); // filtered by type

        using var tooLong = await client.GetAsync(new Uri("/admin/audit/export.csv?text=" + new string('x', 201), UriKind.Relative));
        Assert.Equal(HttpStatusCode.BadRequest, tooLong.StatusCode);

        await using var db = await factory.Services.GetRequiredService<IDbContextFactory<MkitsDbContext>>().CreateDbContextAsync();
        Assert.True(await db.AuditEvents.AnyAsync(e => e.EventType == AuditEventTypes.AuditExported));

        // The recording player decrypts and audits a look once: in the interactive page, not already while prerendering.
        var recording = new Recording
        {
            Id = Guid.NewGuid(),
            SessionId = Guid.NewGuid(),
            FileName = "prerender.mkrec",
            KeyId = new string('a', 32),
            CreatedAt = DateTimeOffset.UtcNow,
            EndedAt = DateTimeOffset.UtcNow,
            ExpiresAt = DateTimeOffset.UtcNow.AddDays(30),
        };
        await File.WriteAllBytesAsync(Path.Combine(factory.DataDirectory, "recordings", recording.FileName), new byte[1]);
        db.Recordings.Add(recording);
        await db.SaveChangesAsync();
        using var player = await client.GetAsync(new Uri($"/admin/recordings/{recording.Id}", UriKind.Relative));
        Assert.Equal(HttpStatusCode.OK, player.StatusCode);
        Assert.Contains("Decrypting", await player.Content.ReadAsStringAsync(), StringComparison.Ordinal);
        Assert.False(await db.AuditEvents.AnyAsync(e => e.EventType == AuditEventTypes.RecordingViewed));

        // 7. "Open in the desktop viewer" (ADR-0032): a redirect to a mkits-viewer:// link with a fresh, redeemable ticket.
        var adminId = (await db.Users.SingleAsync(u => u.UserName == AdminUser)).Id;
        var created = (await factory.Services.GetRequiredService<SessionService>().CreateAdHocAsync(adminId, null)).Session!;
        using var openInApp = await client.GetAsync(new Uri($"/sessions/{created.SessionId}/app", UriKind.Relative));
        Assert.Equal(HttpStatusCode.Redirect, openInApp.StatusCode);
        Assert.True(openInApp.Headers.CacheControl?.NoStore);
        Assert.True(ViewerLaunchLink.TryParse(openInApp.Headers.Location?.OriginalString, out var launch));
        Assert.Equal(created.SessionId, launch.SessionId);
        Assert.Equal(new Uri("https://support.example.test/"), launch.Server);
        Assert.Null(launch.DeviceKey);
        Assert.NotNull(factory.Services.GetRequiredService<ViewerTicketStore>().Redeem(launch.Ticket));

        using var unknownSession = await client.GetAsync(new Uri($"/sessions/{Guid.NewGuid()}/app", UriKind.Relative));
        Assert.Equal("/sessions", HtmlForms.RedirectTarget(unknownSession));

        // 7b. A fresh ticket for the open viewer page to reconnect without a reload.
        using var reconnectTicket = await client.GetAsync(new Uri($"/sessions/{created.SessionId}/ticket", UriKind.Relative));
        Assert.Equal(HttpStatusCode.OK, reconnectTicket.StatusCode);
        Assert.True(reconnectTicket.Headers.CacheControl?.NoStore);
        using (var json = System.Text.Json.JsonDocument.Parse(await reconnectTicket.Content.ReadAsStringAsync()))
        {
            Assert.NotNull(factory.Services.GetRequiredService<ViewerTicketStore>().Redeem(json.RootElement.GetProperty("ticket").GetString()));
        }

        using var noTicket = await client.GetAsync(new Uri($"/sessions/{Guid.NewGuid()}/ticket", UriKind.Relative));
        Assert.Equal(HttpStatusCode.NotFound, noTicket.StatusCode);

        // 7c. A login that just ended (password reset) gets no ticket, although its cookie is only checked once a minute.
        var stamp = await db.Users.Where(u => u.Id == adminId).Select(u => u.SecurityStamp).SingleAsync();
        await db.Users.Where(u => u.Id == adminId).ExecuteUpdateAsync(update => update.SetProperty(u => u.SecurityStamp, "changed"));
        using var endedLogin = await client.GetAsync(new Uri($"/sessions/{created.SessionId}/ticket", UriKind.Relative));
        Assert.Equal(HttpStatusCode.NotFound, endedLogin.StatusCode);
        await db.Users.Where(u => u.Id == adminId).ExecuteUpdateAsync(update => update.SetProperty(u => u.SecurityStamp, stamp));

        // 8. The desktop viewer download for supporters (operator-provided file in /data/agents).
        var viewerDirectory = Path.Combine(factory.DataDirectory, "agents", "windows-x64");
        Directory.CreateDirectory(viewerDirectory);
        await File.WriteAllTextAsync(Path.Combine(viewerDirectory, "MKITS-Viewer.exe"), "viewer");
        using var viewer = await client.GetAsync(new Uri("/downloads/viewer/windows-x64", UriKind.Relative));
        Assert.Equal(HttpStatusCode.OK, viewer.StatusCode);
        Assert.Equal("MKITS-Viewer.exe", viewer.Content.Headers.ContentDisposition?.FileName?.Trim('"'));
        Assert.Equal("viewer", await viewer.Content.ReadAsStringAsync());
        using var missing = await client.GetAsync(new Uri("/downloads/viewer/linux-arm64", UriKind.Relative));
        Assert.Equal(HttpStatusCode.NotFound, missing.StatusCode);
        using var unknownPlatform = await client.GetAsync(new Uri("/downloads/viewer/macos", UriKind.Relative));
        Assert.Equal(HttpStatusCode.NotFound, unknownPlatform.StatusCode);
        using var sessionsPage = await client.GetAsync(new Uri("/sessions", UriKind.Relative));
        Assert.Contains("/downloads/viewer/windows-x64", await sessionsPage.Content.ReadAsStringAsync(), StringComparison.Ordinal);
    }

    [Theory]
    [InlineData("/admin/users")]
    [InlineData("/admin/devices")]
    [InlineData("/admin/ip-bans")]
    [InlineData("/admin/audit")]
    [InlineData("/admin/audit/export.csv")]
    [InlineData("/admin/settings")]
    [InlineData("/sessions")]
    [InlineData("/devices")]
    [InlineData("/admin/downloads/windows-agent")]
    [InlineData("/admin/downloads/linux-agent")]
    [InlineData("/admin/downloads/linux-agent-arm64")]
    [InlineData("/downloads/viewer/windows-x64")]
    public async Task ProtectedPage_Anonymous_RedirectsToLogin(string path)
    {
        using var factory = new MkitsWebApplicationFactory();
        using var client = CreateClient(factory);

        using var response = await client.GetAsync(new Uri(path, UriKind.Relative));

        Assert.Equal(HttpStatusCode.Redirect, response.StatusCode);
        Assert.Contains("/account/login", HtmlForms.RedirectTarget(response), StringComparison.Ordinal);
    }

    [Fact]
    public async Task Logout_WithoutAntiforgeryToken_IsRejected_ButNotWhenAlreadyLoggedOut()
    {
        using var factory = new MkitsWebApplicationFactory();
        using var client = CreateClient(factory);
        client.DefaultRequestHeaders.Accept.ParseAdd("text/html");
        using (await CompleteSetupAsync(factory, client))
        {
        }

        using var content = new FormUrlEncodedContent(new Dictionary<string, string>());
        using var loggedOut = await client.PostAsync(new Uri("/account/logout", UriKind.Relative), content);
        using (await LoginAsync(client, AdminUser, AdminPassword))
        {
        }

        using var again = new FormUrlEncodedContent(new Dictionary<string, string>());
        using var loggedIn = await client.PostAsync(new Uri("/account/logout", UriKind.Relative), again);
        using var stillLoggedIn = await client.GetAsync(new Uri("/account/manage", UriKind.Relative));

        Assert.Equal("/", HtmlForms.RedirectTarget(loggedOut)); // e.g. logged out in another tab before
        Assert.Equal(HttpStatusCode.BadRequest, loggedIn.StatusCode);
        Assert.Contains("This page is out of date", await loggedIn.Content.ReadAsStringAsync(), StringComparison.Ordinal);
        Assert.Equal(HttpStatusCode.OK, stillLoggedIn.StatusCode);
    }

    [Fact]
    public async Task Logout_EndsThisLoginOnly_AlsoForACopiedCookie()
    {
        using var factory = new MkitsWebApplicationFactory();
        using var client = CreateClient(factory);
        using (await CompleteSetupAsync(factory, client))
        {
        }

        using var login = await LoginAsync(client, AdminUser, AdminPassword);
        var copied = login.Headers.GetValues("Set-Cookie").Single(c => c.StartsWith("MKITS.Auth=", StringComparison.Ordinal)).Split(';')[0];
        using var otherComputer = CreateClient(factory);
        using (await LoginAsync(otherComputer, AdminUser, AdminPassword))
        {
        }

        using var thief = factory.CreateClient(new WebApplicationFactoryClientOptions { AllowAutoRedirect = false, HandleCookies = false });
        thief.DefaultRequestHeaders.Add("Cookie", copied);
        using var before = await thief.GetAsync(new Uri("/account/manage", UriKind.Relative));

        // Changing the password renews the cookie; it is still the same login.
        using (await HtmlForms.SubmitAsync(client, "/account/manage", "password", new Dictionary<string, string>
        {
            ["Password.Current"] = AdminPassword,
            ["Password.New"] = AdminPassword,
            ["Password.Confirm"] = AdminPassword,
        }))
        {
        }

        using var page = await client.GetAsync(new Uri("/account/manage", UriKind.Relative));
        using var form = new FormUrlEncodedContent(new Dictionary<string, string>
        {
            ["__RequestVerificationToken"] = HtmlForms.AntiforgeryToken(await page.Content.ReadAsStringAsync())!,
        });
        using var logout = await client.PostAsync(new Uri("/account/logout", UriKind.Relative), form);

        using var after = await thief.GetAsync(new Uri("/account/manage", UriKind.Relative));
        using var stillLoggedIn = await otherComputer.GetAsync(new Uri("/account/manage", UriKind.Relative));

        Assert.Equal(HttpStatusCode.OK, before.StatusCode);
        Assert.Equal("/", HtmlForms.RedirectTarget(logout));
        Assert.Equal(HttpStatusCode.Redirect, after.StatusCode);
        Assert.Equal(HttpStatusCode.OK, stillLoggedIn.StatusCode);
    }

    [Fact]
    public async Task Profile_BrowserLanguage_RemovesTheLanguageCookie_AndABlankNameIsRefused()
    {
        using var factory = new MkitsWebApplicationFactory();
        using var client = CreateClient(factory);
        using (await CompleteSetupAsync(factory, client))
        {
        }

        using (await LoginAsync(client, AdminUser, AdminPassword))
        {
        }

        using var german = await SaveProfileAsync(client, "Admin", "de");
        using var germanPage = await client.GetAsync(new Uri(HtmlForms.RedirectTarget(german)!, UriKind.Relative));
        using var browser = await SaveProfileAsync(client, "Admin", string.Empty);
        using var browserPage = await client.GetAsync(new Uri(HtmlForms.RedirectTarget(browser)!, UriKind.Relative));
        using var blank = await SaveProfileAsync(client, "  ", string.Empty);

        Assert.Contains("<html lang=\"de\"", await germanPage.Content.ReadAsStringAsync(), StringComparison.Ordinal);
        Assert.Contains("<html lang=\"en\"", await browserPage.Content.ReadAsStringAsync(), StringComparison.Ordinal);
        Assert.Equal(HttpStatusCode.OK, blank.StatusCode);
        Assert.Contains("Please enter a display name.", await blank.Content.ReadAsStringAsync(), StringComparison.Ordinal);
    }

    private static Task<HttpResponseMessage> SaveProfileAsync(HttpClient client, string displayName, string culture) =>
        HtmlForms.SubmitAsync(client, "/account/manage", "profile", new Dictionary<string, string>
        {
            ["Profile.DisplayName"] = displayName,
            ["Profile.UiCulture"] = culture,
        });

    [Fact]
    public async Task Login_RecoveryCodeTypedFromPaper_IsAccepted_Once()
    {
        using var factory = new MkitsWebApplicationFactory();
        using var client = CreateClient(factory);
        using (await CompleteSetupAsync(factory, client))
        {
        }

        string code;
        await using (var scope = factory.Services.CreateAsyncScope())
        {
            var users = scope.ServiceProvider.GetRequiredService<UserManager<MkitsUser>>();
            var admin = (await users.FindByNameAsync(AdminUser))!;
            await users.ResetAuthenticatorKeyAsync(admin);
            await users.SetTwoFactorEnabledAsync(admin, true);
            code = (await users.GenerateNewTwoFactorRecoveryCodesAsync(admin, 1))!.Single();
        }

        var typed = " " + string.Concat(code.Where(char.IsLetterOrDigit).Select(char.ToLowerInvariant)) + " ";
        using (await LoginAsync(client, AdminUser, AdminPassword))
        {
        }

        using var accepted = await HtmlForms.SubmitAsync(client, "/account/login-recovery", "login-recovery", new Dictionary<string, string> { ["Input.Code"] = typed });

        using var other = CreateClient(factory);
        using (await LoginAsync(other, AdminUser, AdminPassword))
        {
        }

        using var usedUp = await HtmlForms.SubmitAsync(other, "/account/login-recovery", "login-recovery", new Dictionary<string, string> { ["Input.Code"] = code });

        Assert.Equal(HttpStatusCode.Redirect, accepted.StatusCode);
        Assert.Equal(HttpStatusCode.OK, usedUp.StatusCode);
        Assert.Contains("Invalid recovery code.", await usedUp.Content.ReadAsStringAsync(), StringComparison.Ordinal);
    }

    [Theory]
    [InlineData("ABCDE-FGHJK", "ABCDE-FGHJK")]
    [InlineData(" abcde fghjk ", "ABCDE-FGHJK")]
    [InlineData("abcde\u2013fghjk", "ABCDE-FGHJK")]
    [InlineData("abc", "ABC")]
    [InlineData(null, "")]
    public void RecoveryCodes_Normalize_ReturnsTheIssuedForm(string? typed, string expected) =>
        Assert.Equal(expected, RecoveryCodes.Normalize(typed));

    [Theory]
    [InlineData("/account/manage", "/account/manage")]
    [InlineData("//evil.example/", "/")]
    public async Task CultureSwitch_SetsCookie_AndRedirectsOnlyLocally(string returnUrl, string expectedLocation)
    {
        using var factory = new MkitsWebApplicationFactory();
        using var client = CreateClient(factory);

        using var response = await client.GetAsync(new Uri($"/culture/set?culture=de&returnUrl={Uri.EscapeDataString(returnUrl)}", UriKind.Relative));

        Assert.Equal(HttpStatusCode.Redirect, response.StatusCode);
        Assert.Equal(expectedLocation, HtmlForms.RedirectTarget(response));
        Assert.Contains(response.Headers.GetValues("Set-Cookie"), c => c.StartsWith(".AspNetCore.Culture=", StringComparison.Ordinal));
    }

    [Fact]
    public async Task HomePage_FollowsBrowserLanguage()
    {
        using var factory = new MkitsWebApplicationFactory();
        using var client = CreateClient(factory);
        using var request = new HttpRequestMessage(HttpMethod.Get, new Uri("/", UriKind.Relative));
        request.Headers.AcceptLanguage.ParseAdd("de-DE,de;q=0.9");

        using var response = await client.SendAsync(request);

        Assert.Contains("Sitzungscode", await response.Content.ReadAsStringAsync(), StringComparison.Ordinal);
    }

    private static HttpClient CreateClient(MkitsWebApplicationFactory factory) =>
        factory.CreateClient(new WebApplicationFactoryClientOptions { AllowAutoRedirect = false });

    private static Dictionary<string, string> SetupFields(string token) => new()
    {
        ["Input.Token"] = token,
        ["Input.UserName"] = AdminUser,
        ["Input.Email"] = "admin@example.test",
        ["Input.DisplayName"] = "Admin",
        ["Input.Password"] = AdminPassword,
        ["Input.ConfirmPassword"] = AdminPassword,
    };

    private static Task<HttpResponseMessage> CompleteSetupAsync(MkitsWebApplicationFactory factory, HttpClient client)
    {
        var token = factory.Services.GetRequiredService<SetupTokenService>().CurrentToken!;
        return HtmlForms.SubmitAsync(client, "/setup", "setup", SetupFields(token));
    }

    private static Task<HttpResponseMessage> LoginAsync(HttpClient client, string userName, string password) =>
        HtmlForms.SubmitAsync(client, "/account/login", "login", new Dictionary<string, string>
        {
            ["Input.UserName"] = userName,
            ["Input.Password"] = password,
        });
}
