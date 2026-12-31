// SPDX-License-Identifier: AGPL-3.0-only
// Copyright (C) MK-ITSolutions and contributors

using MKITS.SupportSuite.Common.Files;

namespace MKITS.SupportSuite.Common.Tests;

public sealed class TransferFilesStorageTests : IDisposable
{
    private readonly string _directory = Directory.CreateTempSubdirectory("mkits-files-").FullName;

    public void Dispose() => Directory.Delete(_directory, recursive: true);

    [Fact]
    public void CreatePart_MoreThanTheDiskHolds_FailsAtOnce_AndLeavesNothing()
    {
        const long size = 1L << 50; // a petabyte

        var error = Assert.ThrowsAny<IOException>(() => TransferFiles.CreatePart(_directory, "image.iso", size));

        Assert.Equal("disk_full", TransferFiles.FailureReason(error, _directory, size));
        Assert.Empty(Directory.GetFiles(_directory));
    }

    [Fact]
    public async Task CreatePart_HasOnlyWhatWasWritten()
    {
        string path;
        await using (var stream = TransferFiles.CreatePart(_directory, "a.bin", 1_000_000))
        {
            path = stream.Name;
            await stream.WriteAsync(new byte[10]);
        }

        Assert.Equal(10, new FileInfo(path).Length);
        Assert.EndsWith(TransferFiles.PartSuffix, path, StringComparison.Ordinal);
    }

    [Fact]
    public void FailureReason_TellsAFullDiskFromOtherErrors()
    {
        var full = OperatingSystem.IsWindows() ? unchecked((int)0x80070070) : 28; // ERROR_DISK_FULL, ENOSPC

        Assert.Equal("disk_full", TransferFiles.FailureReason(new IOException("full", full), _directory, 1));
        Assert.Equal("io", TransferFiles.FailureReason(new IOException("other"), _directory, 1));
        Assert.Equal("io", TransferFiles.FailureReason(new UnauthorizedAccessException(), _directory, long.MaxValue));
    }

    [Fact]
    public async Task MarkAsFromInternet_StaysWithTheFileWhenItIsRenamed()
    {
        var part = Path.Combine(_directory, "setup.exe.part");
        await File.WriteAllTextAsync(part, "x");

        TransferFiles.MarkAsFromInternet(part);
        var path = Path.Combine(_directory, "setup.exe");
        File.Move(part, path);

        Assert.Equal("x", await File.ReadAllTextAsync(path));
        Assert.Single(Directory.GetFiles(_directory)); // no extra file on Linux
        if (OperatingSystem.IsWindows())
        {
            Assert.Contains("ZoneId=3", await File.ReadAllTextAsync(path + ":Zone.Identifier"), StringComparison.Ordinal);
        }
    }
}
