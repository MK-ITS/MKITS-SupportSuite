// SPDX-License-Identifier: AGPL-3.0-only
// Copyright (C) MK-ITSolutions and contributors

using Microsoft.Extensions.Options;

namespace MKITS.SupportSuite.Server.Features.ServerUpdates;

/// <summary>Whether and where the server looks for a newer release of itself (<c>Mkits:Updates</c>).</summary>
public sealed class ServerUpdateOptions
{
    public const string SectionName = "Mkits:Updates";

    /// <summary>
    /// Asks <see cref="ReleasesUrl"/> once a day whether a newer release exists and e-mails the Admins about it (decided by
    /// the owner, 2026-12-24: on by default). Turn it off where the server must not connect to the internet.
    /// </summary>
    public bool CheckForServerUpdates { get; set; } = true;

    /// <summary>GitHub API address of the latest release (a fork can point to its own repository).</summary>
    public string ReleasesUrl { get; set; } = "https://api.github.com/repos/MK-ITS/MKITS-SupportSuite/releases/latest";
}

public sealed class ServerUpdateOptionsValidator : IValidateOptions<ServerUpdateOptions>
{
    public ValidateOptionsResult Validate(string? name, ServerUpdateOptions options)
    {
        ArgumentNullException.ThrowIfNull(options);
        return !options.CheckForServerUpdates
            || (Uri.TryCreate(options.ReleasesUrl, UriKind.Absolute, out var uri) && uri.Scheme == Uri.UriSchemeHttps)
                ? ValidateOptionsResult.Success
                : ValidateOptionsResult.Fail("Mkits:Updates:ReleasesUrl must be an https URL.");
    }
}
