// SPDX-License-Identifier: AGPL-3.0-only
// Copyright (C) MK-ITSolutions and contributors

using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging.Abstractions;
using MKITS.SupportSuite.Server.Infrastructure.Data;
using MKITS.SupportSuite.Server.Tests.TestSupport;

namespace MKITS.SupportSuite.Server.Tests.Infrastructure;

public sealed class DatabaseCheckTests : IDbContextFactory<MkitsDbContext>, IDisposable
{
    private readonly string _path = Path.Combine(Path.GetTempPath(), $"mkits-check-{Guid.NewGuid():N}.db");
    private readonly RecordingNotificationOutbox _outbox = new();

    public MkitsDbContext CreateDbContext() =>
        new(new DbContextOptionsBuilder<MkitsDbContext>().UseSqlite(DatabaseSetup.BuildConnectionString(_path)).Options);

    public void Dispose()
    {
        SqliteConnection.ClearAllPools();
        File.Delete(_path);
    }

    [Fact]
    public async Task Check_SoundDatabase_SaysNothing()
    {
        await CreateAsync();

        Assert.True(await CheckAsync());
        Assert.Empty(_outbox.Items);
    }

    [Theory]
    [InlineData(0.5)] // somewhere in the data: everything else still works
    [InlineData(0.0)] // not even the header is left
    public async Task Check_DamagedFile_TellsTheAdmins(double where)
    {
        await CreateAsync();
        SqliteConnection.ClearAllPools();
        await using (var file = File.OpenWrite(_path))
        {
            file.Position = (long)(file.Length * where) / 4096 * 4096;
            var garbage = new byte[16 * 4096];
            Array.Fill(garbage, (byte)0xA5);
            await file.WriteAsync(garbage);
        }

        Assert.False(await CheckAsync());
        Assert.Equal("Mail_DatabaseDamaged_Subject", Assert.Single(_outbox.Items).SubjectKey);
    }

    [Fact]
    public async Task DatabaseOfANewerServer_IsRecognized()
    {
        await using var db = CreateDbContext();
        Assert.Null(await DatabaseSetup.FindUnknownMigrationAsync(db, CancellationToken.None)); // no file yet
        await db.Database.MigrateAsync();
        Assert.Null(await DatabaseSetup.FindUnknownMigrationAsync(db, CancellationToken.None));

        await db.Database.ExecuteSqlRawAsync("INSERT INTO __EFMigrationsHistory (MigrationId, ProductVersion) VALUES ('99990101000000_FromTheFuture', '99.0.0')");

        Assert.Equal("99990101000000_FromTheFuture", await DatabaseSetup.FindUnknownMigrationAsync(db, CancellationToken.None));
    }

    private async Task CreateAsync()
    {
        await using var db = CreateDbContext();
        await db.Database.MigrateAsync();
        await db.Database.ExecuteSqlRawAsync(
            "CREATE TABLE Filler (Data BLOB); WITH RECURSIVE n(i) AS (SELECT 1 UNION ALL SELECT i + 1 FROM n WHERE i < 2000) INSERT INTO Filler SELECT randomblob(500) FROM n;");
    }

    private async Task<bool> CheckAsync()
    {
        using var check = new DatabaseCheck(this, _outbox, TimeProvider.System, NullLogger<DatabaseCheck>.Instance);
        return await check.CheckAsync(CancellationToken.None);
    }
}
