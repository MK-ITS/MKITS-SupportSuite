// SPDX-License-Identifier: AGPL-3.0-only
// Copyright (C) MK-ITSolutions and contributors

using System.Globalization;
using MKITS.SupportSuite.Agent.Linux.Native;

namespace MKITS.SupportSuite.Agent.Linux.Permanent;

/// <summary>
/// Keeps this process's open files and sockets to itself when it starts a program of the logged-on user. Our own code and
/// .NET open everything with close-on-exec, but libraries do not always (GStreamer's internal sockets), and a
/// descriptor of a root process in the hands of a user is a way in.
/// </summary>
internal static class InheritedDescriptors
{
    /// <summary>Marks everything except the standard streams as close-on-exec.</summary>
    public static void KeepPrivate()
    {
        foreach (var path in Directory.EnumerateFileSystemEntries("/proc/self/fd").ToList())
        {
            if (int.TryParse(Path.GetFileName(path), NumberStyles.None, CultureInfo.InvariantCulture, out var fd) && fd > 2)
            {
                _ = LibcNative.SetDescriptorFlags(fd, LibcNative.SetDescriptorFlagsCommand, LibcNative.DescriptorCloseOnExec);
            }
        }
    }
}
