// SPDX-License-Identifier: AGPL-3.0-only
// Copyright (C) MK-ITSolutions and contributors

using System.Globalization;

namespace MKITS.SupportSuite.Agent.Core.Updates;

/// <summary>
/// Files for the update health check (ADR-0036). The new agent writes its build to the <i>connected</i> marker once it
/// has connected to the server; the updater waits for that and restores the previous version otherwise. A build that
/// failed is not installed again for <see cref="FailedBuildPause"/> – without it, every check would install and roll it
/// back again. Starting a service is not enough: a build that starts but cannot connect takes the device offline, and
/// an offline device never receives the fix.
/// </summary>
public static class UpdateHealth
{
    /// <summary>How long the new version has to connect to the server.</summary>
    public static readonly TimeSpan ConnectTimeout = TimeSpan.FromMinutes(3);

    /// <summary>How long a failed build is skipped (a network outage during an update should not block a good build forever).</summary>
    public static readonly TimeSpan FailedBuildPause = TimeSpan.FromDays(1);

    /// <summary>Records that this build has connected. Best effort: a full disk must not stop the agent.</summary>
    public static void MarkConnected(string markerPath, long build)
    {
        ArgumentNullException.ThrowIfNull(markerPath);
        try
        {
            Directory.CreateDirectory(Path.GetDirectoryName(markerPath)!);
            File.WriteAllText(markerPath, build.ToString(CultureInfo.InvariantCulture));
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            // the updater then rolls back – the agent itself keeps working
        }
    }

    /// <summary>Whether <paramref name="build"/> has written the marker.</summary>
    public static bool HasConnected(string markerPath, long build) =>
        ReadLines(markerPath) is [var first, ..] && long.TryParse(first, NumberStyles.None, CultureInfo.InvariantCulture, out var marked) && marked == build;

    /// <summary>Remembers that <paramref name="build"/> failed at <paramref name="now"/>.</summary>
    public static void RecordFailed(string path, long build, DateTimeOffset now)
    {
        ArgumentNullException.ThrowIfNull(path);
        try
        {
            File.WriteAllText(path, string.Create(CultureInfo.InvariantCulture, $"{build}\n{now.UtcDateTime:yyyy-MM-ddTHH:mm:ssZ}\n"));
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            // then it is tried again at the next check
        }
    }

    /// <summary>
    /// Whether <paramref name="build"/> failed less than <see cref="FailedBuildPause"/> ago. The file holds the build and
    /// the UTC time (also written by the Linux update script: <c>date -u +%Y-%m-%dT%H:%M:%SZ</c>).
    /// </summary>
    public static bool ShouldSkip(string path, long build, DateTimeOffset now) =>
        ReadLines(path) is [var first, var second, ..]
        && long.TryParse(first, NumberStyles.None, CultureInfo.InvariantCulture, out var failed) && failed == build
        && DateTimeOffset.TryParse(second, CultureInfo.InvariantCulture, DateTimeStyles.AssumeUniversal, out var at)
        && now - at is var age && age >= -ClockTolerance && age < FailedBuildPause; // a time in the future is not trusted

    /// <summary>A recorded time this far ahead of the clock still counts; anything later is ignored (clock changed, garbage).</summary>
    private static readonly TimeSpan ClockTolerance = TimeSpan.FromMinutes(5);

    private static string[] ReadLines(string path)
    {
        try
        {
            return File.Exists(path) ? File.ReadAllText(path).Split('\n', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries) : [];
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            return [];
        }
    }
}
