// SPDX-License-Identifier: AGPL-3.0-only
// Copyright (C) MK-ITSolutions and contributors

using Microsoft.Extensions.Options;

namespace MKITS.SupportSuite.Server.Features.ServerUpdates;

/// <summary>Registration of the daily check for a newer server release.</summary>
public static class ServerUpdateSetup
{
    public static IServiceCollection AddMkitsServerUpdates(this IServiceCollection services, IConfiguration configuration)
    {
        services.AddOptions<ServerUpdateOptions>().Bind(configuration.GetSection(ServerUpdateOptions.SectionName)).ValidateOnStart();
        services.AddSingleton<IValidateOptions<ServerUpdateOptions>, ServerUpdateOptionsValidator>();
        // No redirects: the feed must answer itself, over https – an untrusted answer must not send the request elsewhere.
        services.AddHttpClient(ServerUpdateCheck.HttpClientName, client => client.Timeout = TimeSpan.FromSeconds(30))
            .ConfigurePrimaryHttpMessageHandler(() => new SocketsHttpHandler { AllowAutoRedirect = false });
        services.AddSingleton(provider => ActivatorUtilities.CreateInstance<ServerUpdateCheck>(provider));
        services.AddHostedService(provider => provider.GetRequiredService<ServerUpdateCheck>());
        return services;
    }
}
