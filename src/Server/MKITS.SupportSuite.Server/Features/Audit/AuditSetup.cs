// SPDX-License-Identifier: AGPL-3.0-only
// Copyright (C) MK-ITSolutions and contributors

using Microsoft.Extensions.Options;

namespace MKITS.SupportSuite.Server.Features.Audit;

/// <summary>Registration of the audit log feature.</summary>
public static class AuditSetup
{
    public static IServiceCollection AddMkitsAudit(this IServiceCollection services, IConfiguration configuration)
    {
        // Singleton: one writer lock for the whole process keeps the hash chain linear.
        services.AddSingleton<IAuditLog, AuditLog>();
        services.AddSingleton<AuditLogReader>();

        services.AddOptions<HistoryOptions>().Bind(configuration.GetSection(HistoryOptions.SectionName)).ValidateOnStart();
        services.AddSingleton<IValidateOptions<HistoryOptions>, HistoryOptionsValidator>();
        services.AddSingleton<RetentionGuard>();
        services.AddSingleton<HistoryRetention>();
        services.AddHostedService(provider => provider.GetRequiredService<HistoryRetention>());
        return services;
    }
}
