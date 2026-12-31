// SPDX-License-Identifier: AGPL-3.0-only
// Copyright (C) MK-ITSolutions and contributors

using System.Collections.Concurrent;
using Microsoft.EntityFrameworkCore;
using MKITS.SupportSuite.Server.Infrastructure.Data;

namespace MKITS.SupportSuite.Server.Features.Devices;

/// <summary>
/// When and from where devices were last seen, and the versions they reported: collected in memory and stored together.
/// SQLite has one writer at a time, and a waiting writer blocks its thread. When every device came back at once (a
/// restart of the server), a write per connection used up all threads, and sessions that were already running stood
/// still for seconds. One transaction for all of them takes milliseconds.
/// </summary>
public sealed class DeviceSightings(IDbContextFactory<MkitsDbContext> dbFactory)
{
    /// <summary>Per transaction, so that other writers get their turn in between.</summary>
    internal const int BatchSize = 200;

    private readonly ConcurrentDictionary<Guid, Sighting> _pending = new();

    /// <summary>Notes a sighting; what is <c>null</c> keeps its stored value. Never waits.</summary>
    public void Add(Guid deviceId, DateTimeOffset at, string? ip = null, string? osName = null, string? osVersion = null, string? agentVersion = null)
    {
        var sighting = new Sighting(at, ip, osName, osVersion, agentVersion);
        _pending.AddOrUpdate(deviceId, sighting, (_, earlier) => sighting.Over(earlier));
    }

    /// <summary>
    /// Stores what was noted. If the database refuses, it stays noted for the next time. Called by
    /// <see cref="DeviceSightingWriter"/> only: a second caller at the same moment would return before the first is done.
    /// </summary>
    public async Task StoreAsync(CancellationToken cancellationToken = default)
    {
        foreach (var ids in _pending.Keys.Chunk(BatchSize))
        {
            var batch = new List<(Guid DeviceId, Sighting Sighting)>(ids.Length);
            foreach (var id in ids)
            {
                if (_pending.TryRemove(id, out var sighting))
                {
                    batch.Add((id, sighting));
                }
            }

            try
            {
                await StoreBatchAsync(batch, cancellationToken).ConfigureAwait(false);
            }
            catch
            {
                foreach (var (id, sighting) in batch)
                {
                    _pending.AddOrUpdate(id, sighting, (_, later) => later.Over(sighting));
                }

                throw;
            }
        }
    }

    private async Task StoreBatchAsync(List<(Guid DeviceId, Sighting Sighting)> batch, CancellationToken cancellationToken)
    {
        await using var db = await dbFactory.CreateDbContextAsync(cancellationToken).ConfigureAwait(false);
        await using var transaction = await db.Database.BeginTransactionAsync(cancellationToken).ConfigureAwait(false);
        foreach (var (id, sighting) in batch)
        {
            // Only these columns: a device that an Admin renames or moves at this moment keeps the change.
            await db.Devices.Where(d => d.Id == id)
                .ExecuteUpdateAsync(
                    set => set
                        .SetProperty(d => d.LastSeenAt, sighting.At)
                        .SetProperty(d => d.LastIp, d => sighting.Ip ?? d.LastIp)
                        .SetProperty(d => d.OsName, d => sighting.OsName ?? d.OsName)
                        .SetProperty(d => d.OsVersion, d => sighting.OsVersion ?? d.OsVersion)
                        .SetProperty(d => d.AgentVersion, d => sighting.AgentVersion ?? d.AgentVersion),
                    cancellationToken).ConfigureAwait(false);
        }

        await transaction.CommitAsync(cancellationToken).ConfigureAwait(false);
    }

    private sealed record Sighting(DateTimeOffset At, string? Ip, string? OsName, string? OsVersion, string? AgentVersion)
    {
        /// <summary>This sighting, filled up with what only the earlier one knew. The time never goes back.</summary>
        public Sighting Over(Sighting earlier) => new(
            At > earlier.At ? At : earlier.At, Ip ?? earlier.Ip, OsName ?? earlier.OsName, OsVersion ?? earlier.OsVersion, AgentVersion ?? earlier.AgentVersion);
    }
}

/// <summary>Stores the <see cref="DeviceSightings"/> every few seconds and once more when the server stops.</summary>
public sealed partial class DeviceSightingWriter(DeviceSightings sightings, TimeProvider timeProvider, ILogger<DeviceSightingWriter> logger) : BackgroundService
{
    private static readonly TimeSpan Interval = TimeSpan.FromSeconds(2);

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        using var timer = new PeriodicTimer(Interval, timeProvider);
        while (await timer.WaitForNextTickAsync(stoppingToken).ConfigureAwait(false))
        {
            await StoreAsync(stoppingToken).ConfigureAwait(false);
        }
    }

    public override async Task StopAsync(CancellationToken cancellationToken)
    {
        await base.StopAsync(cancellationToken).ConfigureAwait(false);

        // The connections are closed by now (RelayShutdown): every device was seen until a moment ago.
        await StoreAsync(cancellationToken).ConfigureAwait(false);
    }

    private async Task StoreAsync(CancellationToken cancellationToken)
    {
        try
        {
            await sightings.StoreAsync(cancellationToken).ConfigureAwait(false);
        }
        catch (Exception ex) when (DatabaseErrors.IsDatabaseProblem(ex))
        {
            LogStoreFailed(logger, ex);
        }
        catch (ObjectDisposedException)
        {
            // The services are gone already (a host that was disposed while it stopped).
        }
    }

    [LoggerMessage(Level = LogLevel.Warning, Message = "When devices were last seen could not be stored; it is tried again")]
    private static partial void LogStoreFailed(ILogger logger, Exception exception);
}
