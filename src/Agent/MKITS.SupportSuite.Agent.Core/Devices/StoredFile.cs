// SPDX-License-Identifier: AGPL-3.0-only
// Copyright (C) MK-ITSolutions and contributors

namespace MKITS.SupportSuite.Agent.Core.Devices;

/// <summary>Reads the installed agent's own files (configuration, device identity).</summary>
public static class StoredFile
{
    /// <summary>
    /// Reads a file, or returns <see langword="null"/> when it does not exist. A file that exists but cannot be read
    /// right now – a virus scanner or backup holding it, a disk error, broken permissions – throws instead: treating it
    /// as missing would make the agent believe it is not installed or not enrolled and stop for good, although the next
    /// start could read it. The services let such errors restart them (Windows recovery actions, systemd
    /// <c>Restart=on-failure</c>).
    /// </summary>
    /// <exception cref="IOException">The file exists but could not be read.</exception>
    /// <exception cref="UnauthorizedAccessException">The file exists but may not be read (or is a folder).</exception>
    public static byte[]? ReadIfPresent(string path)
    {
        try
        {
            return File.ReadAllBytes(path);
        }
        catch (Exception ex) when (ex is FileNotFoundException or DirectoryNotFoundException)
        {
            return null;
        }
    }
}
