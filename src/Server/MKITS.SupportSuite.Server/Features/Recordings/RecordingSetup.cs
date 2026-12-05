// SPDX-License-Identifier: AGPL-3.0-only
// Copyright (C) MK-ITSolutions and contributors

using Microsoft.Extensions.Options;

namespace MKITS.SupportSuite.Server.Features.Recordings;

/// <summary>Registration of session recordings (ADR-0031).</summary>
public static class RecordingSetup
{
    /// <summary>Agents announce this in <c>Hello.capabilities</c> when they can record.</summary>
    public const string Capability = "recording.v0";

    public static IServiceCollection AddMkitsRecordings(this IServiceCollection services, IConfiguration configuration)
    {
        services.AddOptions<RecordingOptions>()
            .Bind(configuration.GetSection(RecordingOptions.SectionName))
            .ValidateOnStart();
        services.AddSingleton<IValidateOptions<RecordingOptions>, RecordingOptionsValidator>();
        services.AddSingleton<RecordingKeyStore>();
        services.AddSingleton<RecordingStore>();
        services.AddSingleton<RecordingRetention>();
        services.AddSingleton<RecordingLibrary>();
        services.AddHostedService(provider => provider.GetRequiredService<RecordingRetention>());
        return services;
    }
}
