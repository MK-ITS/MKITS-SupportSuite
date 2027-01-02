// SPDX-License-Identifier: AGPL-3.0-only
// Copyright (C) MK-ITSolutions and contributors

using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore;
using MKITS.SupportSuite.Common;
using MKITS.SupportSuite.Server.Infrastructure.Configuration;

namespace MKITS.SupportSuite.Server.Infrastructure.Data;

/// <summary>
/// Registers the SQLite database and applies migrations at startup.
/// </summary>
public static partial class DatabaseSetup
{
    public static IServiceCollection AddMkitsDatabase(this IServiceCollection services)
    {
        // A factory is used by singletons (audit log, IP ban service) that need their own short-lived context;
        // request-scoped code (Identity, endpoints) gets a scoped context created by the same factory.
        services.AddDbContextFactory<MkitsDbContext>((provider, options) =>
        {
            var dataDirectory = provider.GetRequiredService<DataDirectory>();
            options.UseSqlite(BuildConnectionString(dataDirectory.DatabasePath));
        });
        services.AddScoped(provider => provider.GetRequiredService<IDbContextFactory<MkitsDbContext>>().CreateDbContext());
        services.AddSingleton<DatabaseCheck>();
        services.AddHostedService(provider => provider.GetRequiredService<DatabaseCheck>());

        return services;
    }

    /// <summary>
    /// Applies pending migrations and switches the database to WAL mode (better concurrency, safe online backups).
    /// Returns <c>false</c> if the database belongs to a newer server: migrations only run forward, and an older server
    /// working on it fails somewhere later, or stores data the newer one cannot read.
    /// </summary>
    public static async Task<bool> InitializeDatabaseAsync(this WebApplication app, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(app);

        var factory = app.Services.GetRequiredService<IDbContextFactory<MkitsDbContext>>();
        await using var db = await factory.CreateDbContextAsync(cancellationToken).ConfigureAwait(false);

        if (await FindUnknownMigrationAsync(db, cancellationToken).ConfigureAwait(false) is { } unknown)
        {
            var logger = app.Services.GetRequiredService<ILoggerFactory>().CreateLogger(typeof(DatabaseSetup));
            LogNewerDatabase(logger, unknown, ProductInfo.Version);
            return false;
        }

        await db.Database.MigrateAsync(cancellationToken).ConfigureAwait(false);
        await db.Database.ExecuteSqlRawAsync("PRAGMA journal_mode=WAL;", cancellationToken).ConfigureAwait(false);
        return true;
    }

    /// <summary>The newest migration in the database that this server does not know, or <c>null</c>.</summary>
    internal static async Task<string?> FindUnknownMigrationAsync(MkitsDbContext db, CancellationToken cancellationToken) =>
        (await db.Database.GetAppliedMigrationsAsync(cancellationToken).ConfigureAwait(false)).Except(db.Database.GetMigrations(), StringComparer.Ordinal).LastOrDefault();

    [LoggerMessage(Level = LogLevel.Critical, Message = "The database was used by a newer server (migration {Migration}); this one is {Version} and cannot work with it. Run the newer image again, or restore the backup made before the update (mkits-restore.sh, installation guide section 10)")]
    private static partial void LogNewerDatabase(ILogger logger, string migration, string version);

    internal static string BuildConnectionString(string databasePath) =>
        new SqliteConnectionStringBuilder
        {
            DataSource = databasePath,
            Mode = SqliteOpenMode.ReadWriteCreate,
            Cache = SqliteCacheMode.Private,
            Pooling = true,
            DefaultTimeout = 30,
        }.ToString();
}
