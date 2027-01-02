// SPDX-License-Identifier: AGPL-3.0-only
// Copyright (C) MK-ITSolutions and contributors

using System.Security.Claims;
using Microsoft.AspNetCore.Identity;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using MKITS.SupportSuite.Server.Features.Audit;
using MKITS.SupportSuite.Server.Features.Identity;
using MKITS.SupportSuite.Server.Features.Sessions;
using MKITS.SupportSuite.Server.Infrastructure.Data;

namespace MKITS.SupportSuite.Server.Tests.Features;

public sealed class UserAdministrationTests : IAsyncLifetime, IDisposable
{
    private readonly MkitsWebApplicationFactory _factory = new();
    private AsyncServiceScope _scope;
    private UserManager<MkitsUser> _users = default!;
    private UserAdministration _admin = default!;
    private Guid _adminId;

    public async Task InitializeAsync()
    {
        _scope = _factory.Services.CreateAsyncScope();
        _users = _scope.ServiceProvider.GetRequiredService<UserManager<MkitsUser>>();
        _admin = _scope.ServiceProvider.GetRequiredService<UserAdministration>();

        var admin = new MkitsUser { Id = Guid.NewGuid(), UserName = "root", Email = "root@example.test", DisplayName = "Root" };
        Assert.True((await _users.CreateAsync(admin, "a long admin passphrase")).Succeeded);
        Assert.True((await _users.AddToRoleAsync(admin, Roles.Admin)).Succeeded);
        _adminId = admin.Id;
    }

    public async Task DisposeAsync() => await _scope.DisposeAsync();

    public void Dispose() => _factory.Dispose();

    [Fact]
    public async Task Create_GeneratesWorkingInitialPassword_AndRole()
    {
        var result = await _admin.CreateAsync(_adminId, "anna", "anna@example.test", "Anna", Roles.User, "de");

        Assert.True(result.Succeeded);
        var anna = await _users.FindByNameAsync("anna");
        Assert.NotNull(anna);
        Assert.Equal("de", anna.UiCulture);
        Assert.True(await _users.CheckPasswordAsync(anna, result.Secret!));
        Assert.True(await _users.IsInRoleAsync(anna, Roles.User));
    }

    [Theory]
    [InlineData("disabled")]
    [InlineData("demoted")]
    [InlineData("password")]
    [InlineData("twoFactorSetUp")]
    public async Task UserAccess_OfAnOpenPage_EndsWhenTheAccountChanges(string change)
    {
        var reader = _factory.Services.GetRequiredService<UserAccessReader>();
        Assert.True((await _admin.CreateAsync(_adminId, "anna", "anna@example.test", "Anna", Roles.Admin, null)).Succeeded);
        var anna = (await _users.FindByNameAsync("anna"))!;
        var withoutTwoFactor = await reader.GetAsync(await PrincipalAsync(anna));
        await _users.SetTwoFactorEnabledAsync(anna, true);
        var principal = await PrincipalAsync(anna); // as in the page's circuit from now on

        var before = await reader.GetAsync(principal);
        var result = change switch
        {
            "disabled" => await _admin.SetDisabledAsync(_adminId, anna.Id, true),
            "demoted" => await _admin.SetRoleAsync(_adminId, anna.Id, Roles.User),
            "password" => await _admin.ResetPasswordAsync(_adminId, anna.Id),
            _ => (await _users.SetTwoFactorEnabledAsync(anna, true)).Succeeded ? AdminActionResult.Ok() : AdminActionResult.Fail(), // as on the user's own page
        };

        Assert.Equal(new UserAccess(anna.Id, IsSupporter: true, IsAdmin: false), withoutTwoFactor); // Admins need 2FA
        Assert.Equal(new UserAccess(anna.Id, IsSupporter: true, IsAdmin: true), before);
        Assert.True(result.Succeeded);
        Assert.Equal(UserAccess.None, await reader.GetAsync(principal));
        Assert.Equal(UserAccess.None, await reader.GetAsync(new ClaimsPrincipal(new ClaimsIdentity())));
    }

    [Fact]
    public async Task UserAccess_AfterLogoutInAnotherTab_Ends_OtherLoginsStay()
    {
        var reader = _factory.Services.GetRequiredService<UserAccessReader>();
        var root = (await _users.FindByNameAsync("root"))!;
        var here = await PrincipalAsync(root);
        here.Identities.First().AddClaim(RevokedLogins.NewLoginClaim());
        var elsewhere = await PrincipalAsync(root);
        elsewhere.Identities.First().AddClaim(RevokedLogins.NewLoginClaim());

        await _factory.Services.GetRequiredService<RevokedLogins>().RevokeAsync(here, root.Id);
        var afterRestart = ActivatorUtilities.CreateInstance<RevokedLogins>(_factory.Services);
        await afterRestart.LoadAsync();

        Assert.Equal(UserAccess.None, await reader.GetAsync(here));
        Assert.True((await reader.GetAsync(elsewhere)).IsSupporter);
        Assert.True(afterRestart.IsRevoked(here));
        Assert.False(afterRestart.IsRevoked(elsewhere));
    }

    private Task<ClaimsPrincipal> PrincipalAsync(MkitsUser user) =>
        _scope.ServiceProvider.GetRequiredService<IUserClaimsPrincipalFactory<MkitsUser>>().CreateAsync(user);

    [Fact]
    public async Task Create_DuplicateUserName_FailsWithMessage()
    {
        var result = await _admin.CreateAsync(_adminId, "root", "other@example.test", "x", Roles.User, null);

        Assert.False(result.Succeeded);
        Assert.NotEmpty(result.Errors);
    }

    [Fact]
    public async Task SelfActions_AreRefused()
    {
        Assert.Equal(new[] { UserAdministration.ErrorSelf }, (await _admin.SetDisabledAsync(_adminId, _adminId, true)).Errors);
        Assert.Equal(new[] { UserAdministration.ErrorSelf }, (await _admin.SetRoleAsync(_adminId, _adminId, Roles.User)).Errors);
        Assert.Equal(new[] { UserAdministration.ErrorSelf }, (await _admin.ResetTwoFactorAsync(_adminId, _adminId)).Errors);
        Assert.Equal(new[] { UserAdministration.ErrorSelf }, (await _admin.ResetPasswordAsync(_adminId, _adminId)).Errors);
        Assert.Equal(new[] { UserAdministration.ErrorSelf }, (await _admin.DeleteAsync(_adminId, _adminId)).Errors);
    }

    [Fact]
    public async Task LastActiveAdmin_CannotBeDemotedDisabledOrDeleted_ByAnotherAdmin()
    {
        // A second admin who is disabled does not count as "active".
        var other = await CreateUserAsync("helper", Roles.Admin);
        Assert.True((await _admin.SetDisabledAsync(_adminId, other.Id, true)).Succeeded);

        var actorId = other.Id; // pretend the disabled helper tries to act on root
        Assert.Equal(new[] { UserAdministration.ErrorLastAdmin }, (await _admin.SetDisabledAsync(actorId, _adminId, true)).Errors);
        Assert.Equal(new[] { UserAdministration.ErrorLastAdmin }, (await _admin.SetRoleAsync(actorId, _adminId, Roles.User)).Errors);
        Assert.Equal(new[] { UserAdministration.ErrorLastAdmin }, (await _admin.DeleteAsync(actorId, _adminId)).Errors);
    }

    [Fact]
    public async Task Create_WithoutDisplayName_LongUserName_IsCutToTheColumn()
    {
        var name = new string('n', 150);

        var anna = await CreateUserAsync(name, Roles.User, displayName: " ");

        Assert.Equal(name[..UserAdministration.MaxDisplayNameLength], anna.DisplayName);
    }

    [Fact]
    public async Task Edit_ChangesNamesAndEmail_TheUserStaysLoggedIn()
    {
        var anna = await CreateUserAsync("anna", Roles.User);
        var reader = _factory.Services.GetRequiredService<UserAccessReader>();
        var principal = await PrincipalAsync(anna);

        var result = await _admin.EditAsync(_adminId, anna.Id, " anna.berg ", "anna.berg@example.test", " Anna\u202E Berg ");

        Assert.True(result.Succeeded, string.Join(", ", result.Errors));
        var changed = await ReloadAsync(anna.Id);
        Assert.Equal("anna.berg", changed.UserName);
        Assert.Equal("Anna  Berg", changed.DisplayName); // without the character that turns the text around
        await using var check = _factory.Services.CreateAsyncScope();
        var users = check.ServiceProvider.GetRequiredService<UserManager<MkitsUser>>();
        Assert.Equal(anna.Id, (await users.FindByNameAsync("ANNA.BERG"))?.Id);
        Assert.Equal(anna.Id, (await users.FindByEmailAsync("anna.berg@example.test"))?.Id);
        Assert.Null(await users.FindByNameAsync("anna"));
        Assert.Equal(anna.Id, (await reader.GetAsync(principal)).UserId);
    }

    [Theory]
    [InlineData("root", "other@example.test", "Anna")]
    [InlineData("anna", "root@example.test", "Anna")]
    [InlineData(" ", "other@example.test", "Anna")]
    [InlineData("anna", "other@example.test", " ")]
    public async Task Edit_TakenOrMissing_ChangesNothing(string userName, string email, string displayName)
    {
        var anna = await CreateUserAsync("anna", Roles.User);

        var result = await _admin.EditAsync(_adminId, anna.Id, userName, email, displayName);

        Assert.False(result.Succeeded);
        Assert.NotEmpty(result.Errors);
        var unchanged = await ReloadAsync(anna.Id);
        Assert.Equal((anna.UserName, anna.Email, anna.DisplayName), (unchanged.UserName, unchanged.Email, unchanged.DisplayName));
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task DeleteOrDisable_KeepsTheHistory_AndRevokesUnusedCodes(bool delete)
    {
        var anna = await CreateUserAsync("anna", Roles.User);
        var sessions = _factory.Services.GetRequiredService<SessionService>();
        var used = (await sessions.CreateAdHocAsync(anna.Id, "used")).Session!;
        await sessions.RedeemCodeAsync(used.Code, new AgentInfo("PC-1", null));
        var open = (await sessions.CreateAdHocAsync(anna.Id, "open")).Session!;

        var result = delete ? await _admin.DeleteAsync(_adminId, anna.Id) : await _admin.SetDisabledAsync(_adminId, anna.Id, true);

        Assert.True(result.Succeeded, string.Join(", ", result.Errors));
        var all = await sessions.ListAsync(null, includeEnded: true);
        Assert.Equal(SessionEndReasons.Revoked, Assert.Single(all, s => s.Id == open.SessionId).EndReason);
        Assert.NotEqual(SessionStatus.Ended, Assert.Single(all, s => s.Id == used.SessionId).Status);
        Assert.Null((await sessions.RedeemCodeAsync(open.Code, new AgentInfo("PC-2", null))).SessionId);

        await using var db = await _factory.Services.GetRequiredService<IDbContextFactory<MkitsDbContext>>().CreateDbContextAsync();
        Assert.Equal(!delete, await db.Users.AnyAsync(u => u.Id == anna.Id));
        Assert.Equal(!delete, await db.UserRoles.AnyAsync(r => r.UserId == anna.Id));
        Assert.Equal(delete, await db.AuditEvents.AnyAsync(e => e.EventType == AuditEventTypes.UserDeleted && e.TargetId == anna.Id.ToString()));
    }

    [Fact]
    public async Task TwoAdmins_DisablingEachOtherAtOnce_OneAdminStays()
    {
        var other = await CreateUserAsync("peer", Roles.Admin);
        await using var scopeA = _factory.Services.CreateAsyncScope();
        await using var scopeB = _factory.Services.CreateAsyncScope();
        var adminA = scopeA.ServiceProvider.GetRequiredService<UserAdministration>();
        var adminB = scopeB.ServiceProvider.GetRequiredService<UserAdministration>();

        var results = await Task.WhenAll(
            Task.Run(() => adminA.SetDisabledAsync(_adminId, other.Id, true)),
            Task.Run(() => adminB.SetDisabledAsync(other.Id, _adminId, true)));

        Assert.Single(results, r => r.Succeeded);
        Assert.Single(results, r => r.Errors.SequenceEqual(new[] { UserAdministration.ErrorLastAdmin }));
        await using var check = _factory.Services.CreateAsyncScope();
        var users = check.ServiceProvider.GetRequiredService<UserManager<MkitsUser>>();
        Assert.Single(await users.GetUsersInRoleAsync(Roles.Admin), a => !a.IsDisabled);
    }

    [Fact]
    public async Task SetRole_ChangesTheRole_AndKeepsExactlyOne()
    {
        var anna = await CreateUserAsync("anna3", Roles.User);

        Assert.True((await _admin.SetRoleAsync(_adminId, anna.Id, Roles.Admin)).Succeeded);
        Assert.True((await _admin.SetRoleAsync(_adminId, anna.Id, Roles.Admin)).Succeeded); // unchanged role: still fine

        await using var check = _factory.Services.CreateAsyncScope();
        var users = check.ServiceProvider.GetRequiredService<UserManager<MkitsUser>>();
        Assert.Equal(Roles.Admin, Assert.Single(await users.GetRolesAsync((await users.FindByIdAsync(anna.Id.ToString()))!)));
    }

    [Fact]
    public async Task Disable_BlocksSignIn()
    {
        var anna = await CreateUserAsync("anna2", Roles.User);
        var signIn = _scope.ServiceProvider.GetRequiredService<SignInManager<MkitsUser>>();

        Assert.True((await _admin.SetDisabledAsync(_adminId, anna.Id, true)).Succeeded);

        var reloaded = await ReloadAsync(anna.Id);
        Assert.True(reloaded.IsDisabled);
        Assert.False(await signIn.CanSignInAsync(reloaded));
    }

    [Fact]
    public async Task ResetPassword_ReturnsNewWorkingPassword()
    {
        var anna = await CreateUserAsync("anna3", Roles.User);

        var result = await _admin.ResetPasswordAsync(_adminId, anna.Id);

        Assert.True(result.Succeeded);
        Assert.True(await _users.CheckPasswordAsync(await ReloadAsync(anna.Id), result.Secret!));
    }

    [Fact]
    public async Task List_ContainsRolesAndStatus()
    {
        await CreateUserAsync("bob", Roles.User);

        var list = await _admin.ListAsync();

        Assert.Contains(list, u => u.UserName == "root" && u.Role == Roles.Admin);
        Assert.Contains(list, u => u.UserName == "bob" && u.Role == Roles.User && !u.IsDisabled);
    }

    [Fact]
    public async Task OpenAdminPages_SeeWhatOtherAdminsChanged_OneAdminStays()
    {
        // Unlike above, both pages have been open (and used) for a while: each has loaded both Admins already.
        var other = await CreateUserAsync("longopen", Roles.Admin);
        await using var pageA = _factory.Services.CreateAsyncScope();
        await using var pageB = _factory.Services.CreateAsyncScope();
        foreach (var page in new[] { pageA, pageB })
        {
            var users = page.ServiceProvider.GetRequiredService<UserManager<MkitsUser>>();
            Assert.Equal(2, (await users.GetUsersInRoleAsync(Roles.Admin)).Count);
        }

        var first = await pageA.ServiceProvider.GetRequiredService<UserAdministration>().SetDisabledAsync(_adminId, other.Id, true);
        var second = await pageB.ServiceProvider.GetRequiredService<UserAdministration>().SetDisabledAsync(other.Id, _adminId, true);

        Assert.True(first.Succeeded);
        Assert.Equal(new[] { UserAdministration.ErrorLastAdmin }, second.Errors);
    }

    [Fact]
    public async Task ResetTwoFactor_UserChangedSinceThePageLoadedThem_IsReallyReset()
    {
        var anna = await CreateUserAsync("anna4", Roles.User);
        Assert.True((await _users.SetTwoFactorEnabledAsync(anna, true)).Succeeded);
        await using var page = _factory.Services.CreateAsyncScope();
        var pageUsers = page.ServiceProvider.GetRequiredService<UserManager<MkitsUser>>();
        Assert.NotNull(await pageUsers.FindByIdAsync(anna.Id.ToString())); // loaded by the open page …
        anna.LastLoginAt = DateTimeOffset.UtcNow;
        Assert.True((await _users.UpdateAsync(anna)).Succeeded); // … then the user signs in

        var result = await page.ServiceProvider.GetRequiredService<UserAdministration>().ResetTwoFactorAsync(_adminId, anna.Id);

        Assert.True(result.Succeeded, string.Join(", ", result.Errors));
        Assert.False((await ReloadAsync(anna.Id)).TwoFactorEnabled);
    }

    /// <summary>The user as stored now; this test's own scope would return the copy it already loaded.</summary>
    private async Task<MkitsUser> ReloadAsync(Guid id)
    {
        _scope.ServiceProvider.GetRequiredService<MkitsDbContext>().ChangeTracker.Clear();
        return (await _users.FindByIdAsync(id.ToString()))!;
    }

    private async Task<MkitsUser> CreateUserAsync(string name, string role, string? displayName = null)
    {
        var result = await _admin.CreateAsync(_adminId, name, $"{name}@example.test", displayName ?? name, role, null);
        Assert.True(result.Succeeded, string.Join(", ", result.Errors));
        return (await _users.FindByNameAsync(name))!;
    }
}
