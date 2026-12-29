// SPDX-License-Identifier: AGPL-3.0-only
// Copyright (C) MK-ITSolutions and contributors

using Microsoft.Win32;

namespace MKITS.SupportSuite.Common.Files;

/// <summary>
/// The user's Downloads folder as their file manager shows it. <c>%USERPROFILE%\Downloads</c> and <c>~/Downloads</c>
/// are only the defaults: Windows' folder can be moved (OneDrive's folder backup, folder redirection by policy, the
/// user's own choice), and Linux desktops name it after the language (<c>~/Téléchargements</c>) via XDG user
/// directories. Received files used to land in a folder that was created on demand next to the real one – where the
/// user did not look for them.
/// </summary>
public static class DownloadsFolder
{
    /// <summary>Known folder ID of Downloads (FOLDERID_Downloads); Explorer stores its location under this name.</summary>
    private const string WindowsDownloadsId = "{374DE290-123F-4565-9164-39C4925E467B}";

    /// <summary>The Downloads folder of the current user; the profile folder if none exists.</summary>
    public static string Resolve()
    {
        var home = Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);
        var configured = OperatingSystem.IsWindows() ? FromWindowsShellFolders() : FromXdgUserDirs(home);
        if (configured is not null && Directory.Exists(configured))
        {
            return configured;
        }

        var fallback = Path.Combine(home, "Downloads");
        return Directory.Exists(fallback) || string.IsNullOrEmpty(home) ? fallback : home;
    }

    /// <summary>The path Explorer uses (<c>User Shell Folders</c>, with environment variables expanded), or <c>null</c>.</summary>
    [System.Runtime.Versioning.SupportedOSPlatform("windows")]
    private static string? FromWindowsShellFolders()
    {
        try
        {
            using var key = Registry.CurrentUser.OpenSubKey(@"Software\Microsoft\Windows\CurrentVersion\Explorer\User Shell Folders");
            return key?.GetValue(WindowsDownloadsId, null, RegistryValueOptions.None) is string { Length: > 0 } path
                ? Environment.ExpandEnvironmentVariables(path)
                : null;
        }
        catch (Exception ex) when (ex is System.Security.SecurityException or UnauthorizedAccessException or IOException)
        {
            return null;
        }
    }

    /// <summary><c>XDG_DOWNLOAD_DIR</c> from <c>$XDG_CONFIG_HOME/user-dirs.dirs</c> (default <c>~/.config</c>), or <c>null</c>.</summary>
    private static string? FromXdgUserDirs(string home)
    {
        var configHome = Environment.GetEnvironmentVariable("XDG_CONFIG_HOME");
        var file = Path.Combine(string.IsNullOrEmpty(configHome) ? Path.Combine(home, ".config") : configHome, "user-dirs.dirs");
        try
        {
            return File.Exists(file) ? ParseXdgDownloadDir(File.ReadAllText(file), home) : null;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            return null;
        }
    }

    /// <summary>
    /// Reads <c>XDG_DOWNLOAD_DIR="$HOME/…"</c> or an absolute path from a <c>user-dirs.dirs</c> file (the format
    /// <c>xdg-user-dirs-update</c> writes). <c>$HOME</c> alone means "disabled": <c>null</c>.
    /// </summary>
    internal static string? ParseXdgDownloadDir(string content, string home)
    {
        foreach (var raw in content.Split('\n'))
        {
            var line = raw.Trim();
            if (!line.StartsWith("XDG_DOWNLOAD_DIR=", StringComparison.Ordinal))
            {
                continue;
            }

            var value = line["XDG_DOWNLOAD_DIR=".Length..].Trim();
            if (value.Length >= 2 && value[0] == '"' && value[^1] == '"')
            {
                value = value[1..^1];
            }

            if (value.StartsWith("$HOME", StringComparison.Ordinal))
            {
                var rest = value["$HOME".Length..].TrimStart('/');
                return rest.Length == 0 ? null : home.TrimEnd('/') + "/" + rest; // a POSIX path, also when tested on Windows
            }

            return value.StartsWith('/') ? value : null;
        }

        return null;
    }
}
