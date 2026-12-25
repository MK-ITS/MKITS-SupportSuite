// SPDX-License-Identifier: AGPL-3.0-only
// Copyright (C) MK-ITSolutions and contributors

using Microsoft.Extensions.Options;

namespace MKITS.SupportSuite.Server.Infrastructure.Storage;

/// <summary>Free space kept on the data volume (configuration section <c>Mkits:Storage</c>).</summary>
public sealed class StorageOptions
{
    public const string SectionName = "Mkits:Storage";

    /// <summary>Largest accepted value (10 TiB): anything above is a typo.</summary>
    internal const long MaxMinFreeMegabytes = 10L * 1024 * 1024;

    /// <summary>
    /// Below this much free space on the data volume, recordings stop and the Admins are warned, so the database (logins,
    /// audit log, sessions) keeps room to work. <c>0</c> turns the check off.
    /// </summary>
    public long MinFreeMegabytes { get; set; } = 2048;
}

public sealed class StorageOptionsValidator : IValidateOptions<StorageOptions>
{
    public ValidateOptionsResult Validate(string? name, StorageOptions options)
    {
        ArgumentNullException.ThrowIfNull(options);
        return options.MinFreeMegabytes is < 0 or > StorageOptions.MaxMinFreeMegabytes
            ? ValidateOptionsResult.Fail($"Mkits:Storage:MinFreeMegabytes must be between 0 and {StorageOptions.MaxMinFreeMegabytes}.")
            : ValidateOptionsResult.Success;
    }
}
