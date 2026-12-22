// SPDX-License-Identifier: AGPL-3.0-only
// Copyright (C) MK-ITSolutions and contributors

using MKITS.SupportSuite.Agent.Core.Updates;

namespace MKITS.SupportSuite.Agent.Core.Tests;

public sealed class UpdateHealthTests : IDisposable
{
    private readonly string _folder = Directory.CreateTempSubdirectory("mkits-health-").FullName;
    private readonly DateTimeOffset _now = new(2026, 12, 22, 10, 0, 0, TimeSpan.Zero);

    public void Dispose() => Directory.Delete(_folder, recursive: true);

    [Fact]
    public void MarkConnected_IsSeenForThatBuildOnly()
    {
        var marker = Path.Combine(_folder, "sub", "connected");
        Assert.False(UpdateHealth.HasConnected(marker, 42));

        UpdateHealth.MarkConnected(marker, 42); // creates the folder

        Assert.True(UpdateHealth.HasConnected(marker, 42));
        Assert.False(UpdateHealth.HasConnected(marker, 41)); // an old build that connected does not count
    }

    [Fact]
    public void FailedBuild_IsSkippedForADay_ThenTriedAgain()
    {
        var failed = Path.Combine(_folder, "failed-build");
        UpdateHealth.RecordFailed(failed, 42, _now);

        Assert.True(UpdateHealth.ShouldSkip(failed, 42, _now.AddHours(23)));
        Assert.False(UpdateHealth.ShouldSkip(failed, 43, _now)); // a newer build is installed
        Assert.False(UpdateHealth.ShouldSkip(failed, 42, _now + UpdateHealth.FailedBuildPause));
    }

    [Fact]
    public void ShouldSkip_ReadsTheLinuxScriptsFormat_AndToleratesGarbage()
    {
        var failed = Path.Combine(_folder, "failed-build");
        File.WriteAllText(failed, "42\n2026-12-22T09:30:00Z\n"); // printf '%s\n%s\n' build "$(date -u +%Y-%m-%dT%H:%M:%SZ)"
        Assert.True(UpdateHealth.ShouldSkip(failed, 42, _now));

        File.WriteAllText(failed, "42\n2027-12-22T09:30:00Z\n"); // a year ahead: would block the build for a year
        Assert.False(UpdateHealth.ShouldSkip(failed, 42, _now));

        File.WriteAllText(failed, "not a build");
        Assert.False(UpdateHealth.ShouldSkip(failed, 42, _now));
        Assert.False(UpdateHealth.ShouldSkip(Path.Combine(_folder, "missing"), 42, _now));
    }
}
