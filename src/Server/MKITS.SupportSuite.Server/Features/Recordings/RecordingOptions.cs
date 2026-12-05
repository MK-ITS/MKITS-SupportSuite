// SPDX-License-Identifier: AGPL-3.0-only
// Copyright (C) MK-ITSolutions and contributors

using Microsoft.Extensions.Options;

namespace MKITS.SupportSuite.Server.Features.Recordings;

/// <summary>Whether sessions are recorded (ADR-0018, ADR-0031). Stored as int.</summary>
public enum RecordingPolicy
{
    Off = 1,

    /// <summary>The supporter decides when the session starts.</summary>
    Optional = 2,

    /// <summary>Always recorded; agents that cannot record are refused.</summary>
    Required = 3,
}

/// <summary>Session recording settings (<c>Mkits:Recording</c>).</summary>
public sealed class RecordingOptions
{
    public const string SectionName = "Mkits:Recording";

    /// <summary>Recording of ad-hoc sessions: <c>Off</c> or <c>Required</c> (<c>Optional</c> follows with the supporter's choice).</summary>
    public RecordingPolicy AdHoc { get; set; } = RecordingPolicy.Off;

    /// <summary>Upper limit of one recording; further chunks are dropped (and the truncation audited).</summary>
    public long MaxBytesPerSession { get; set; } = 2L * 1024 * 1024 * 1024;

    /// <summary>Recordings are deleted this many days after they started.</summary>
    public int RetentionDays { get; set; } = 30;
}

public sealed class RecordingOptionsValidator : IValidateOptions<RecordingOptions>
{
    public ValidateOptionsResult Validate(string? name, RecordingOptions options)
    {
        ArgumentNullException.ThrowIfNull(options);

        var errors = new List<string>();
        if (options.AdHoc is not (RecordingPolicy.Off or RecordingPolicy.Required))
        {
            errors.Add("Mkits:Recording:AdHoc must be Off or Required.");
        }

        if (options.MaxBytesPerSession < 1024 * 1024)
        {
            errors.Add("Mkits:Recording:MaxBytesPerSession must be at least 1 MiB.");
        }

        if (options.RetentionDays is < 1 or > 3650)
        {
            errors.Add("Mkits:Recording:RetentionDays must be between 1 and 3650.");
        }

        return errors.Count == 0 ? ValidateOptionsResult.Success : ValidateOptionsResult.Fail(errors);
    }
}
