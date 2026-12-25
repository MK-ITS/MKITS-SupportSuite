// SPDX-License-Identifier: AGPL-3.0-only
// Copyright (C) MK-ITSolutions and contributors

using Microsoft.AspNetCore.Identity;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.AspNetCore.TestHost;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using MKITS.SupportSuite.Server.Features.Audit;
using MKITS.SupportSuite.Server.Features.Identity;
using MKITS.SupportSuite.Server.Features.Notifications;
using MKITS.SupportSuite.Server.Infrastructure.Data;
using MKITS.SupportSuite.Server.Tests.TestSupport;

namespace MKITS.SupportSuite.Server.Tests.Features;

/// <summary>Emergency access from the command line for an Admin who lost the password or the second factor (ADR-0038).</summary>
public sealed class AdminRecoveryTests : IDisposable
{
    private const string OldPassword = "a long test passphrase";

    private readonly MkitsWebApplicationFactory _baseFactory = new();
    private readonly FakeEmailSender _mails = new();
    private readonly WebApplicationFactory<Program> _factory;

    public AdminRecoveryTests()
    {
        _factory = _baseFactory.WithWebHostBuilder(builder =>
        {
            builder.UseSetting("Mkits:Smtp:Host", "smtp.example.test");
            builder.UseSetting("Mkits:Smtp:From", "MKITS <mkits@example.test>");
            builder.ConfigureTestServices(services => services.AddSingleton<IEmailSender>(_mails));
        });
    }

    public void Dispose()
    {
        _factory.Dispose();
        _baseFactory.Dispose();
    }

    [Fact]
    public async Task Command_RecoversALockedOutAdmin_WithANewPasswordAndNoSecondFactor()
    {
        var admin = await CreateUserAsync("anna", Roles.Admin, lockedOut: true);
        await CreateUserAsync("bert", Roles.Admin);
        var output = new StringWriter();

        var exitCode = await AdminRecoveryCommand.RunAsync(_factory.Services, ["recover-admin", "anna"], output);

        Assert.Equal(0, exitCode);
        var password = output.ToString().Split('\n').Single(l => l.StartsWith("New password", StringComparison.Ordinal)).Split(':')[1].Trim();
        await using var scope = _factory.Services.CreateAsyncScope();
        var users = scope.ServiceProvider.GetRequiredService<UserManager<MkitsUser>>();
        var recovered = (await users.FindByIdAsync(admin.Id.ToString()))!;
        Assert.True(await users.CheckPasswordAsync(recovered, password));
        Assert.False(await users.CheckPasswordAsync(recovered, OldPassword));
        Assert.False(recovered.TwoFactorEnabled);
        Assert.False(recovered.IsDisabled);
        Assert.False(await users.IsLockedOutAsync(recovered));
        Assert.NotEqual(admin.SecurityStamp, recovered.SecurityStamp); // other logins end

        var db = scope.ServiceProvider.GetRequiredService<MkitsDbContext>();
        Assert.True(await db.AuditEvents.AnyAsync(e => e.EventType == AuditEventTypes.UserRecovered && e.TargetId == admin.Id.ToString()));

        // Every Admin hears about it – a recovery nobody asked for points to someone on the server.
        Assert.Equal(2, _mails.Sent.Count);
        Assert.All(_mails.Sent, m => Assert.Contains("anna", m.Body, StringComparison.Ordinal));
    }

    [Fact]
    public async Task Command_RefusesAccountsThatAreNotAdmins()
    {
        await CreateUserAsync("sven", Roles.Supporter);
        var output = new StringWriter();

        Assert.Equal(1, await AdminRecoveryCommand.RunAsync(_factory.Services, ["recover-admin", "sven"], output));
        Assert.Equal(1, await AdminRecoveryCommand.RunAsync(_factory.Services, ["recover-admin", "nobody"], output));
        Assert.Empty(_mails.Sent);
    }

    public static TheoryData<string[]> WrongUsages => new()
    {
        { ["recover-admin"] },
        { ["recover-admin", " "] },
        { ["recover-admin", "anna", "extra"] },
    };

    public static TheoryData<string[], bool> Verbs => new()
    {
        { ["recover-admin", "anna"], true },
        { ["--urls=http://+:5080"], false },
        { [], false },
    };

    [Theory]
    [MemberData(nameof(WrongUsages))]
    public async Task Command_WrongUsage_ExitsWithTwo(string[] args)
    {
        var output = new StringWriter();

        Assert.Equal(2, await AdminRecoveryCommand.RunAsync(_factory.Services, args, output));
        Assert.StartsWith("Usage:", output.ToString(), StringComparison.Ordinal);
    }

    [Theory]
    [MemberData(nameof(Verbs))]
    public void IsRequested_OnlyForTheVerb(string[] args, bool expected) =>
        Assert.Equal(expected, AdminRecoveryCommand.IsRequested(args));

    private async Task<MkitsUser> CreateUserAsync(string name, string role, bool lockedOut = false)
    {
        await using var scope = _factory.Services.CreateAsyncScope();
        var users = scope.ServiceProvider.GetRequiredService<UserManager<MkitsUser>>();
        var user = new MkitsUser { Id = Guid.NewGuid(), UserName = name, Email = $"{name}@example.test", DisplayName = name, UiCulture = "en" };
        Assert.True((await users.CreateAsync(user, OldPassword)).Succeeded);
        Assert.True((await users.AddToRoleAsync(user, role)).Succeeded);
        if (lockedOut)
        {
            Assert.True((await users.SetTwoFactorEnabledAsync(user, true)).Succeeded);
            Assert.True((await users.SetLockoutEndDateAsync(user, DateTimeOffset.UtcNow.AddHours(1))).Succeeded);
            user.IsDisabled = true;
            Assert.True((await users.UpdateAsync(user)).Succeeded);
        }

        return (await users.FindByIdAsync(user.Id.ToString()))!;
    }
}
