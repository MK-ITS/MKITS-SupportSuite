// SPDX-License-Identifier: AGPL-3.0-only
// Copyright (C) MK-ITSolutions and contributors

using System.Runtime.Versioning;
using System.Text;
using Microsoft.Win32;
using MKITS.SupportSuite.Common.Viewer;

namespace MKITS.SupportSuite.Viewer.Core.Registration;

/// <summary>
/// Registers the viewer as the handler of <c>mkits-viewer://</c> links for the current user only (ADR-0032) – no
/// administrator rights, no installer. Done on every start, so a moved or updated executable keeps working.
/// </summary>
public static class SchemeRegistration
{
    /// <summary>File name of the Linux desktop entry.</summary>
    public const string DesktopFileName = "mkits-viewer.desktop";

    /// <summary>MIME type browsers look up for the scheme on Linux.</summary>
    public const string SchemeMimeType = "x-scheme-handler/" + ViewerLaunchLink.Scheme;

    /// <summary>
    /// Windows: <c>HKCU\Software\Classes\mkits-viewer</c> with <c>shell\open\command</c> = <c>"exe" "%1"</c>.
    /// </summary>
    [SupportedOSPlatform("windows")]
    public static void RegisterWindows(string executable, string displayName)
    {
        ArgumentException.ThrowIfNullOrEmpty(executable);
        ArgumentException.ThrowIfNullOrEmpty(displayName);
        if (executable.Contains('"', StringComparison.Ordinal))
        {
            throw new ArgumentException("The executable path must not contain quotes.", nameof(executable));
        }

        using var scheme = Registry.CurrentUser.CreateSubKey($@"Software\Classes\{ViewerLaunchLink.Scheme}", writable: true);
        scheme.SetValue(string.Empty, "URL:" + displayName);
        scheme.SetValue("URL Protocol", string.Empty);
        using (var icon = scheme.CreateSubKey("DefaultIcon", writable: true))
        {
            icon.SetValue(string.Empty, $"\"{executable}\",0");
        }

        using var command = scheme.CreateSubKey(@"shell\open\command", writable: true);
        command.SetValue(string.Empty, WindowsCommand(executable));
    }

    /// <summary>The command Windows runs for a link: the executable and the link as one quoted argument.</summary>
    public static string WindowsCommand(string executable) => $"\"{executable}\" \"%1\"";

    /// <summary>
    /// Linux: writes <c>~/.local/share/applications/mkits-viewer.desktop</c> (hidden from menus) and returns its path;
    /// the caller then makes it the default handler (<c>xdg-mime default</c>).
    /// </summary>
    public static string WriteDesktopEntry(string applicationsDirectory, string executable, string displayName)
    {
        ArgumentException.ThrowIfNullOrEmpty(applicationsDirectory);

        var content = DesktopEntry(executable, displayName);
        Directory.CreateDirectory(applicationsDirectory);
        var path = Path.Combine(applicationsDirectory, DesktopFileName);
        File.WriteAllText(path, content, new UTF8Encoding(encoderShouldEmitUTF8Identifier: false));
        return path;
    }

    /// <summary><c>$XDG_DATA_HOME/applications</c>, by default <c>~/.local/share/applications</c>.</summary>
    public static string DefaultApplicationsDirectory =>
        Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "applications");

    /// <summary>The desktop entry (freedesktop.org Desktop Entry Specification 1.5) for the scheme handler.</summary>
    public static string DesktopEntry(string executable, string displayName)
    {
        ArgumentException.ThrowIfNullOrEmpty(executable);
        ArgumentException.ThrowIfNullOrEmpty(displayName);
        if (executable.Any(char.IsControl))
        {
            throw new ArgumentException("Control characters are not allowed in a desktop entry.", nameof(executable));
        }

        if (displayName.Any(char.IsControl))
        {
            throw new ArgumentException("Control characters are not allowed in a desktop entry.", nameof(displayName));
        }

        return new StringBuilder()
            .Append("[Desktop Entry]\n")
            .Append("Type=Application\n")
            .Append("Name=").Append(displayName).Append('\n')
            .Append("Exec=").Append(QuoteExec(executable)).Append(" %u\n")
            .Append("Terminal=false\n")
            .Append("NoDisplay=true\n")
            .Append("MimeType=").Append(SchemeMimeType).Append(";\n")
            .ToString();
    }

    /// <summary>
    /// Quotes a program path for <c>Exec</c>: inside double quotes, <c>"</c>, <c>`</c>, <c>$</c> and <c>\</c> are escaped
    /// with a backslash; that backslash is escaped again by the string rules of the format; <c>%</c> becomes <c>%%</c>.
    /// </summary>
    internal static string QuoteExec(string executable)
    {
        var quoted = new StringBuilder("\"");
        foreach (var c in executable)
        {
            switch (c)
            {
                case '"' or '`' or '$':
                    quoted.Append(@"\\").Append(c);
                    break;
                case '\\':
                    quoted.Append(@"\\\\");
                    break;
                case '%':
                    quoted.Append("%%");
                    break;
                default:
                    quoted.Append(c);
                    break;
            }
        }

        return quoted.Append('"').ToString();
    }
}
