// SPDX-License-Identifier: AGPL-3.0-only
// Copyright (C) MK-ITSolutions and contributors

using MKITS.SupportSuite.Server.Infrastructure.Storage;

namespace MKITS.SupportSuite.Server.Tests.TestSupport;

/// <summary>A data volume whose free space the test decides: plenty, or 100 MB of a 2 GB minimum.</summary>
public sealed class FakeDiskSpace : IDiskSpace
{
    public const long MinimumBytes = 2048L * 1024 * 1024;

    public bool Low { get; set; }

    public DiskSpaceStatus Check() => new(Low ? 100L * 1024 * 1024 : 100L * 1024 * 1024 * 1024, MinimumBytes);
}
