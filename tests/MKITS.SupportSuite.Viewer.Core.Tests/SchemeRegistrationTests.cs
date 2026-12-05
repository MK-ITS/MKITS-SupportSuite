// SPDX-License-Identifier: AGPL-3.0-only
// Copyright (C) MK-ITSolutions and contributors

using MKITS.SupportSuite.Viewer.Core.Registration;

namespace MKITS.SupportSuite.Viewer.Core.Tests;

public sealed class SchemeRegistrationTests
{
    [Fact]
    public void DesktopEntry_HandlesTheScheme_AndStaysOutOfMenus()
    {
        var entry = SchemeRegistration.DesktopEntry("/opt/MKITS Viewer/mkits-viewer.AppImage", "MKITS Viewer");

        Assert.StartsWith("[Desktop Entry]\n", entry, StringComparison.Ordinal);
        Assert.Contains("\nExec=\"/opt/MKITS Viewer/mkits-viewer.AppImage\" %u\n", entry, StringComparison.Ordinal);
        Assert.Contains("\nMimeType=x-scheme-handler/mkits-viewer;\n", entry, StringComparison.Ordinal);
        Assert.Contains("\nNoDisplay=true\n", entry, StringComparison.Ordinal);
        Assert.Contains("\nName=MKITS Viewer\n", entry, StringComparison.Ordinal);
    }

    [Theory]
    [InlineData("/home/a\"b/v", "\"/home/a\\\\\"b/v\"")]
    [InlineData("/home/a$b/v", "\"/home/a\\\\$b/v\"")]
    [InlineData("/home/a`b/v", "\"/home/a\\\\`b/v\"")]
    [InlineData("/home/a\\b/v", "\"/home/a\\\\\\\\b/v\"")]
    [InlineData("/home/100%/v", "\"/home/100%%/v\"")]
    public void QuoteExec_EscapesReservedCharacters(string path, string expected) =>
        Assert.Equal(expected, SchemeRegistration.QuoteExec(path));

    [Theory]
    [InlineData("/opt/v\n[Desktop Entry]\nExec=/bin/evil", "MKITS Viewer")]
    [InlineData("/opt/v", "Name\nExec=/bin/evil")]
    public void DesktopEntry_RejectsLineBreaks(string executable, string name) =>
        Assert.Throws<ArgumentException>(() => SchemeRegistration.DesktopEntry(executable, name));

    [Fact]
    public void WriteDesktopEntry_CreatesTheFile()
    {
        var directory = Path.Combine(Path.GetTempPath(), $"mkits-viewer-apps-{Guid.NewGuid():N}");
        try
        {
            var path = SchemeRegistration.WriteDesktopEntry(directory, "/opt/v/mkits-viewer", "MKITS Viewer");

            Assert.Equal(Path.Combine(directory, SchemeRegistration.DesktopFileName), path);
            Assert.Equal(SchemeRegistration.DesktopEntry("/opt/v/mkits-viewer", "MKITS Viewer"), File.ReadAllText(path));
        }
        finally
        {
            Directory.Delete(directory, recursive: true);
        }
    }

    [Fact]
    public void WindowsCommand_PassesTheLinkAsOneArgument() =>
        Assert.Equal("\"C:\\Tools\\mkits-viewer.exe\" \"%1\"", SchemeRegistration.WindowsCommand(@"C:\Tools\mkits-viewer.exe"));
}
