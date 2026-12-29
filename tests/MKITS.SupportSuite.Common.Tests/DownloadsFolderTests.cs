// SPDX-License-Identifier: AGPL-3.0-only
// Copyright (C) MK-ITSolutions and contributors

using MKITS.SupportSuite.Common.Files;

namespace MKITS.SupportSuite.Common.Tests;

public sealed class DownloadsFolderTests
{
    [Theory]
    [InlineData("XDG_DESKTOP_DIR=\"$HOME/Bureau\"\nXDG_DOWNLOAD_DIR=\"$HOME/Téléchargements\"\n", "/home/anne/Téléchargements")]
    [InlineData("# comment\n  XDG_DOWNLOAD_DIR=\"/data/anne/dl\"  \n", "/data/anne/dl")]
    [InlineData("XDG_DOWNLOAD_DIR=$HOME/Downloads", "/home/anne/Downloads")]
    [InlineData("XDG_DOWNLOAD_DIR=\"$HOME/\"\n", null)] // disabled: the home folder itself
    [InlineData("XDG_DOWNLOAD_DIR=\"relative/path\"\n", null)]
    [InlineData("XDG_MUSIC_DIR=\"$HOME/Music\"\n", null)]
    [InlineData("", null)]
    public void ParseXdgDownloadDir_ReadsTheFileXdgUserDirsWrites(string content, string? expected) =>
        Assert.Equal(expected, DownloadsFolder.ParseXdgDownloadDir(content, "/home/anne"));

    [Fact]
    public void Resolve_ReturnsAnExistingFolderOrTheDefault()
    {
        var folder = DownloadsFolder.Resolve();
        var home = Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);

        Assert.False(string.IsNullOrEmpty(folder));
        Assert.True(Directory.Exists(folder) || folder == Path.Combine(home, "Downloads"));
    }
}
