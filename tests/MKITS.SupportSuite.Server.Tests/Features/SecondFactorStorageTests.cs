// SPDX-License-Identifier: AGPL-3.0-only
// Copyright (C) MK-ITSolutions and contributors

using Microsoft.AspNetCore.Identity;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using MKITS.SupportSuite.Server.Features.Identity;
using MKITS.SupportSuite.Server.Infrastructure.Data;

namespace MKITS.SupportSuite.Server.Tests.Features;

public sealed class SecondFactorStorageTests
{
    [Fact]
    public async Task SecondFactors_AreEncryptedInTheDatabase_AndStillWork()
    {
        using var factory = new MkitsWebApplicationFactory();
        await using var scope = factory.Services.CreateAsyncScope();
        var users = scope.ServiceProvider.GetRequiredService<UserManager<MkitsUser>>();
        var user = await CreateUserAsync(users, "sam");
        await users.ResetAuthenticatorKeyAsync(user);
        var key = (await users.GetAuthenticatorKeyAsync(user))!;
        var codes = (await users.GenerateNewTwoFactorRecoveryCodesAsync(user, 3))!.ToList();

        var stored = await StoredAsync(factory);

        Assert.Equal(2, stored.Count);
        Assert.All(stored, t => Assert.StartsWith(MkitsUserStore.ProtectedPrefix, t.Value, StringComparison.Ordinal));
        Assert.DoesNotContain(stored, t => t.Value!.Contains(key, StringComparison.Ordinal) || t.Value.Contains(codes[0], StringComparison.Ordinal));
        Assert.Equal(3, await users.CountRecoveryCodesAsync(user));
        Assert.True((await users.RedeemTwoFactorRecoveryCodeAsync(user, codes[1])).Succeeded);
        Assert.False((await users.RedeemTwoFactorRecoveryCodeAsync(user, codes[1])).Succeeded);
        Assert.Equal(2, await users.CountRecoveryCodesAsync(user));
    }

    [Fact]
    public async Task ProtectExisting_EncryptsClearTextOfOlderVersions_Once()
    {
        using var factory = new MkitsWebApplicationFactory();
        Guid userId;
        await using (var scope = factory.Services.CreateAsyncScope())
        {
            userId = (await CreateUserAsync(scope.ServiceProvider.GetRequiredService<UserManager<MkitsUser>>(), "sam")).Id;
        }

        await using (var db = await factory.Services.GetRequiredService<IDbContextFactory<MkitsDbContext>>().CreateDbContextAsync())
        {
            db.UserTokens.Add(new IdentityUserToken<Guid>
            {
                UserId = userId,
                LoginProvider = MkitsUserStore.InternalLoginProvider,
                Name = "AuthenticatorKey",
                Value = "OLDCLEARTEXTKEY",
            });
            await db.SaveChangesAsync();
        }

        await using (var scope = factory.Services.CreateAsyncScope())
        {
            var store = (MkitsUserStore)scope.ServiceProvider.GetRequiredService<IUserStore<MkitsUser>>();
            Assert.Equal(1, await store.ProtectExistingAsync());
            Assert.Equal(0, await store.ProtectExistingAsync());
        }

        await using (var scope = factory.Services.CreateAsyncScope())
        {
            var users = scope.ServiceProvider.GetRequiredService<UserManager<MkitsUser>>();
            Assert.Equal("OLDCLEARTEXTKEY", await users.GetAuthenticatorKeyAsync((await users.FindByNameAsync("sam"))!));
        }

        Assert.StartsWith(MkitsUserStore.ProtectedPrefix, Assert.Single(await StoredAsync(factory)).Value, StringComparison.Ordinal);
    }

    [Fact]
    public async Task SecondFactor_CopiedToAnotherUser_IsNotReadable()
    {
        using var factory = new MkitsWebApplicationFactory();
        await using (var scope = factory.Services.CreateAsyncScope())
        {
            var users = scope.ServiceProvider.GetRequiredService<UserManager<MkitsUser>>();
            await users.ResetAuthenticatorKeyAsync(await CreateUserAsync(users, "sam"));
            await users.ResetAuthenticatorKeyAsync(await CreateUserAsync(users, "kim"));
        }

        await using (var db = await factory.Services.GetRequiredService<IDbContextFactory<MkitsDbContext>>().CreateDbContextAsync())
        {
            var tokens = await db.UserTokens.ToListAsync();
            tokens[0].Value = tokens[1].Value;
            await db.SaveChangesAsync();
        }

        await using var check = factory.Services.CreateAsyncScope();
        var manager = check.ServiceProvider.GetRequiredService<UserManager<MkitsUser>>();
        var keys = new[]
        {
            await manager.GetAuthenticatorKeyAsync((await manager.FindByNameAsync("sam"))!),
            await manager.GetAuthenticatorKeyAsync((await manager.FindByNameAsync("kim"))!),
        };
        Assert.Single(keys, k => k is null);
    }

    private static async Task<MkitsUser> CreateUserAsync(UserManager<MkitsUser> users, string name)
    {
        var user = new MkitsUser { UserName = name, Email = name + "@example.test", DisplayName = name };
        Assert.True((await users.CreateAsync(user, "correct horse battery staple")).Succeeded);
        return user;
    }

    private static async Task<List<IdentityUserToken<Guid>>> StoredAsync(MkitsWebApplicationFactory factory)
    {
        await using var db = await factory.Services.GetRequiredService<IDbContextFactory<MkitsDbContext>>().CreateDbContextAsync();
        return await db.UserTokens.AsNoTracking().ToListAsync();
    }
}
