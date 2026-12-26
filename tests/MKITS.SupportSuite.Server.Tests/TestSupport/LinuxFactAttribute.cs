// SPDX-License-Identifier: AGPL-3.0-only
// Copyright (C) MK-ITSolutions and contributors

namespace MKITS.SupportSuite.Server.Tests.TestSupport;

/// <summary>A test that runs a shell script: skipped where there is no <c>/bin/sh</c> (Windows).</summary>
public sealed class LinuxFactAttribute : FactAttribute
{
    public LinuxFactAttribute()
    {
        if (!OperatingSystem.IsLinux())
        {
            Skip = "needs /bin/sh";
        }
    }
}
