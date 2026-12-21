// SPDX-License-Identifier: AGPL-3.0-only
// Copyright (C) MK-ITSolutions and contributors

using Microsoft.AspNetCore.Identity;
using Microsoft.Extensions.DependencyInjection;
using MKITS.SupportSuite.Server.Features.Identity;
using MKITS.SupportSuite.Server.Tests.TestSupport;

namespace MKITS.SupportSuite.Server.Tests.Features;

public sealed class AuthenticatorCodeTests
{
    [Fact]
    public async Task VerifyTwoFactorToken_SameCodeTwice_WorksOnlyOnce()
    {
        using var factory = new MkitsWebApplicationFactory();
        _ = factory.Server; // start the host

        await using var scope = factory.Services.CreateAsyncScope();
        var users = scope.ServiceProvider.GetRequiredService<UserManager<MkitsUser>>();
        var user = new MkitsUser { Id = Guid.NewGuid(), UserName = "otp", Email = "otp@example.test", DisplayName = "Otp" };
        Assert.True((await users.CreateAsync(user, "a long test passphrase")).Succeeded);
        Assert.True((await users.ResetAuthenticatorKeyAsync(user)).Succeeded);
        var code = Totp.Compute((await users.GetAuthenticatorKeyAsync(user))!, DateTimeOffset.UtcNow);
        var provider = users.Options.Tokens.AuthenticatorTokenProvider;

        Assert.True(await users.VerifyTwoFactorTokenAsync(user, provider, code));
        Assert.False(await users.VerifyTwoFactorTokenAsync(user, provider, code)); // replayed
        Assert.False(await users.VerifyTwoFactorTokenAsync(user, provider, " " + code)); // the same number, written differently
        var later = Totp.Compute((await users.GetAuthenticatorKeyAsync(user))!, DateTimeOffset.UtcNow.AddMinutes(10));
        Assert.False(await users.VerifyTwoFactorTokenAsync(user, provider, later)); // outside the window: still checked
    }

    [Fact]
    public void TryUse_PerUser_AndAgainAfterTheRetention()
    {
        var time = new ManualTimeProvider();
        var codes = new UsedAuthenticatorCodes(time);

        Assert.True(codes.TryUse("alice", 123456));
        Assert.False(codes.TryUse("alice", 123456));
        Assert.True(codes.TryUse("bob", 123456)); // another user's code is independent

        time.Advance(UsedAuthenticatorCodes.Retention);
        Assert.True(codes.TryUse("alice", 123456)); // long after the window: an authenticator may show it again
    }
}
