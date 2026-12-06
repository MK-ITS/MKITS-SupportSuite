// SPDX-License-Identifier: AGPL-3.0-only
// Copyright (C) MK-ITSolutions and contributors

using System.ComponentModel;
using System.Diagnostics;
using MKITS.SupportSuite.Viewer.Core.Registration;

namespace MKITS.SupportSuite.Viewer.Desktop.Platform;

/// <summary>Registers this executable as the handler of <c>mkits-viewer://</c> links for the current user (ADR-0032).</summary>
internal static class LinkHandler
{
    /// <summary>Returns <c>null</c> on success, otherwise a short reason (shown in the info window).</summary>
    public static string? Register()
    {
        try
        {
            if (ExecutablePath() is not { } executable)
            {
                return Ui.Get("Info_UnknownExecutable");
            }

            if (OperatingSystem.IsWindows())
            {
                SchemeRegistration.RegisterWindows(executable, Ui.Get("App_Title"));
                return null;
            }

            if (OperatingSystem.IsLinux())
            {
                var directory = SchemeRegistration.DefaultApplicationsDirectory;
                SchemeRegistration.WriteDesktopEntry(directory, executable, Ui.Get("App_Title"));
                RunTool("xdg-mime", "default", SchemeRegistration.DesktopFileName, SchemeRegistration.SchemeMimeType);
                RunTool("update-desktop-database", directory);
                return null;
            }

            return Ui.Get("Info_UnsupportedPlatform");
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or System.Security.SecurityException or ArgumentException)
        {
            return ex.Message;
        }
    }

    /// <summary>
    /// The path the link handler must start. An AppImage runs from a temporary mount; its stable path is in the
    /// <c>APPIMAGE</c> variable the AppImage runtime sets (platform glue, not configuration).
    /// </summary>
    private static string? ExecutablePath() =>
        Environment.GetEnvironmentVariable("APPIMAGE") is { Length: > 0 } appImage ? appImage : Environment.ProcessPath;

    /// <summary>Runs a desktop tool if it is installed (no shell, fixed arguments); a missing tool is not an error.</summary>
    private static void RunTool(string program, params string[] arguments)
    {
        var start = new ProcessStartInfo(program) { UseShellExecute = false };
        foreach (var argument in arguments)
        {
            start.ArgumentList.Add(argument);
        }

        try
        {
            using var process = Process.Start(start);
            process?.WaitForExit(TimeSpan.FromSeconds(5));
        }
        catch (Win32Exception)
        {
            // not installed: most desktops read the entry's MimeType directly
        }
    }
}
