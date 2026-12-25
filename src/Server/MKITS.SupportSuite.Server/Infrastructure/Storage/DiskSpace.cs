// SPDX-License-Identifier: AGPL-3.0-only
// Copyright (C) MK-ITSolutions and contributors

using Microsoft.Extensions.Options;
using MKITS.SupportSuite.Server.Infrastructure.Configuration;

namespace MKITS.SupportSuite.Server.Infrastructure.Storage;

/// <summary>Free space on the data volume compared with the configured minimum.</summary>
/// <param name="AvailableBytes">Free bytes for the server's user; <c>null</c> if unknown or the check is off.</param>
/// <param name="MinimumBytes">The configured minimum (<c>0</c> = check off).</param>
public readonly record struct DiskSpaceStatus(long? AvailableBytes, long MinimumBytes)
{
    /// <summary>Less free space than the minimum. Unknown counts as enough: a failing check must not stop anything.</summary>
    public bool IsLow => AvailableBytes is { } available && available < MinimumBytes;
}

/// <summary>Reads the free space of the data volume. Replaced in tests.</summary>
public interface IDiskSpace
{
    DiskSpaceStatus Check();
}

/// <summary>
/// The data volume holds the database, the keys and the recordings. Recordings can grow large (up to
/// <c>Mkits:Recording:MaxBytesPerSession</c> per session, kept for 30 days); once the volume is full, the database cannot
/// write either – logins, the audit log and new sessions fail. This check lets recordings stop early and warns the Admins.
/// </summary>
public sealed class DataDirectoryDiskSpace(DataDirectory dataDirectory, IOptionsMonitor<StorageOptions> options) : IDiskSpace
{
    public DiskSpaceStatus Check()
    {
        var minimum = options.CurrentValue.MinFreeMegabytes * 1024 * 1024;
        return minimum == 0 ? new DiskSpaceStatus(null, 0) : new DiskSpaceStatus(AvailableBytes(dataDirectory.RootPath), minimum);
    }

    /// <summary>Free bytes of the file system that holds <paramref name="path"/> (one statvfs call), or <c>null</c>.</summary>
    internal static long? AvailableBytes(string path)
    {
        try
        {
            // Unix: any path of the file system works. Windows: only drive roots; a UNC share is not supported and stays unknown.
            var root = OperatingSystem.IsWindows() ? Path.GetPathRoot(path) : path;
            return string.IsNullOrEmpty(root) ? null : new DriveInfo(root).AvailableFreeSpace;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or ArgumentException)
        {
            return null;
        }
    }
}
