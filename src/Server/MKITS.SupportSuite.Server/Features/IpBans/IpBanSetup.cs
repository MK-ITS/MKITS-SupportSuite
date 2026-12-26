// SPDX-License-Identifier: AGPL-3.0-only
// Copyright (C) MK-ITSolutions and contributors

using Microsoft.Extensions.Options;

namespace MKITS.SupportSuite.Server.Features.IpBans;

/// <summary>Registration of the IP ban feature.</summary>
public static class IpBanSetup
{
    public static IServiceCollection AddMkitsIpBans(this IServiceCollection services, IConfiguration configuration)
    {
        services.AddOptions<IpBanOptions>()
            .Bind(configuration.GetSection(IpBanOptions.SectionName))
            .ValidateOnStart();
        services.AddSingleton<IValidateOptions<IpBanOptions>, IpBanOptionsValidator>();

        services.AddSingleton<FailureTracker>();
        services.AddSingleton<IpBanService>();
        services.AddHostedService<IpBanMaintenance>();

        return services;
    }
}

/// <summary>
/// Periodically drops stale failure counters and reloads bans so that expired bans disappear from the snapshot.
/// </summary>
public sealed partial class IpBanMaintenance(
    IpBanService ipBanService,
    FailureTracker failureTracker,
    IOptionsMonitor<IpBanOptions> options,
    TimeProvider timeProvider,
    ILogger<IpBanMaintenance> logger) : BackgroundService
{
    internal static readonly TimeSpan Interval = TimeSpan.FromMinutes(5);

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        using var timer = new PeriodicTimer(Interval, timeProvider);
        while (await timer.WaitForNextTickAsync(stoppingToken).ConfigureAwait(false))
        {
            await RunOnceAsync(stoppingToken).ConfigureAwait(false);
        }
    }

    /// <summary>
    /// One round. A failure (the database busy for longer than its timeout, say) is logged and the next round tries again:
    /// an exception escaping a background service stops the whole server (.NET's default), ending every session.
    /// </summary>
    internal async Task RunOnceAsync(CancellationToken cancellationToken)
    {
        try
        {
            failureTracker.Purge(timeProvider.GetUtcNow(), options.CurrentValue.Window);
            await ipBanService.ReloadAsync(cancellationToken).ConfigureAwait(false);
        }
        catch (Exception ex) when (ex is not OperationCanceledException || !cancellationToken.IsCancellationRequested)
        {
            LogMaintenanceFailed(logger, ex);
        }
    }

    [LoggerMessage(Level = LogLevel.Error, Message = "IP ban maintenance failed; trying again in five minutes")]
    private static partial void LogMaintenanceFailed(ILogger logger, Exception exception);
}
