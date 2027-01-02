// SPDX-License-Identifier: AGPL-3.0-only
// Copyright (C) MK-ITSolutions and contributors

using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using MKITS.SupportSuite.Server.Features.Identity;
using MKITS.SupportSuite.Server.Features.Sessions;
using MKITS.SupportSuite.Server.Infrastructure.Data;

namespace MKITS.SupportSuite.Server.Tests.TestSupport;

/// <summary>Viewer tickets need the login they are for; these helpers stand in for a user who just logged in.</summary>
internal static class TestLogins
{
    /// <summary>A login of the user that is valid now.</summary>
    public static async Task<LoginReference> LoginOfAsync(this IDbContextFactory<MkitsDbContext> database, Guid userId, string loginId = "test-login")
    {
        await using var db = await database.CreateDbContextAsync();
        return new LoginReference((await db.Users.Where(u => u.Id == userId).Select(u => u.SecurityStamp).SingleAsync())!, loginId);
    }

    public static async Task<string?> IssueTicketAsync(
        this SessionService sessions, IDbContextFactory<MkitsDbContext> database, Guid sessionId, Guid userId, bool userIsAdmin) =>
        await sessions.IssueViewerTicketAsync(sessionId, userId, userIsAdmin, await database.LoginOfAsync(userId));

    public static Task<string?> IssueTicketAsync(
        this SessionService sessions, MkitsWebApplicationFactory factory, Guid sessionId, Guid userId, bool userIsAdmin) =>
        sessions.IssueTicketAsync(factory.Services.GetRequiredService<IDbContextFactory<MkitsDbContext>>(), sessionId, userId, userIsAdmin);
}
