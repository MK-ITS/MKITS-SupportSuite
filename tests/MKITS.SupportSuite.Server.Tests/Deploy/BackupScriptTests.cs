// SPDX-License-Identifier: AGPL-3.0-only
// Copyright (C) MK-ITSolutions and contributors

using MKITS.SupportSuite.Server.Tests.TestSupport;

namespace MKITS.SupportSuite.Server.Tests.Deploy;

/// <summary>
/// deploy/docker/mkits-backup.sh against a stand-in for docker: the server is always started again, only the newest
/// archives stay, and nothing is written (or rotated away) without room or without the real volume.
/// </summary>
public sealed class BackupScriptTests : IDisposable
{
    private static readonly string[] StopAndStart = ["compose stop server", "compose start server"];

    private readonly string _root = Directory.CreateTempSubdirectory("mkits-backup-").FullName;
    private readonly string _backups;

    public BackupScriptTests()
    {
        _backups = Path.Combine(_root, "backups");
        Directory.CreateDirectory(_backups);
        Directory.CreateDirectory(Path.Combine(_root, "compose"));
    }

    public void Dispose() => Directory.Delete(_root, recursive: true);

    [LinuxFact]
    public async Task Backup_WritesAnArchive_StartsTheServerAgain_AndKeepsOnlyTheNewest()
    {
        foreach (var day in new[] { "01", "02", "03" })
        {
            await File.WriteAllTextAsync(Path.Combine(_backups, $"mkits-data-2026-01-{day}_000000.tar.gz"), "old");
        }

        await File.WriteAllTextAsync(Path.Combine(_backups, "notes.txt"), "not a backup"); // never touched

        var (exitCode, _) = await RunAsync(keep: "02"); // a leading zero is decimal, not octal

        Assert.Equal(0, exitCode);
        var archives = Directory.GetFiles(_backups, "mkits-data-*").Select(Path.GetFileName).Order(StringComparer.Ordinal).ToList();
        Assert.Equal(2, archives.Count);
        Assert.Equal("mkits-data-2026-01-03_000000.tar.gz", archives[0]);
        ShellScript.AssertForOwnerOnly(Path.Combine(_backups, archives[1]!)); // it holds all keys
        Assert.True(File.Exists(Path.Combine(_backups, "notes.txt")));
        Assert.Equal(StopAndStart, await ComposeCallsAsync());
    }

    [LinuxFact]
    public async Task Backup_SavesTheSettingsToo_AndRotatesThemWithTheirArchive()
    {
        await File.WriteAllTextAsync(Path.Combine(_root, "compose", ".env"), "MKITS_IMAGE=x");
        await File.WriteAllTextAsync(Path.Combine(_root, "compose", "docker-compose.yml"), "services:");
        foreach (var kind in new[] { "data", "config" })
        {
            await File.WriteAllTextAsync(Path.Combine(_backups, $"mkits-{kind}-2026-01-01_000000.tar.gz"), "old");
        }

        var (exitCode, output) = await RunAsync(keep: "1");

        Assert.True(exitCode == 0, output);
        var names = Directory.GetFiles(_backups).Select(f => Path.GetFileName(f)).Order(StringComparer.Ordinal).ToList();
        Assert.Equal(2, names.Count);
        Assert.StartsWith("mkits-config-", names[0], StringComparison.Ordinal);
        Assert.Equal(names[0].Replace("config", "data", StringComparison.Ordinal), names[1]);
        Assert.DoesNotContain("2026-01-01", names[0], StringComparison.Ordinal);
    }

    [LinuxFact]
    public async Task Backup_ThatCannotSaveTheSettings_KeepsTheLastGoodOnes()
    {
        await File.WriteAllTextAsync(Path.Combine(_root, "compose", ".env"), "MKITS_IMAGE=x"); // no docker-compose.yml: tar fails
        foreach (var kind in new[] { "data", "config" })
        {
            await File.WriteAllTextAsync(Path.Combine(_backups, $"mkits-{kind}-2026-01-01_000000.tar.gz"), "old");
        }

        var (exitCode, output) = await RunAsync(keep: "1");

        Assert.Equal(0, exitCode);
        Assert.Contains("could not be saved", output, StringComparison.Ordinal);
        Assert.Equal("mkits-config-2026-01-01_000000.tar.gz", Path.GetFileName(Assert.Single(Directory.GetFiles(_backups, "mkits-config-*"))));
        Assert.Single(Directory.GetFiles(_backups, "mkits-data-*"));
    }

    [LinuxFact]
    public async Task Backup_WithAnInvalidKeep_StopsBeforeAnything()
    {
        foreach (var keep in new[] { "0", "00", "x", "-1" })
        {
            var (exitCode, _) = await RunAsync(keep: keep);

            Assert.Equal(2, exitCode);
        }

        Assert.Empty(Directory.GetFiles(_backups));
        Assert.Empty(await ComposeCallsAsync());
    }

    [LinuxFact]
    public async Task Backup_ThatFails_StillStartsTheServer_AndLeavesNoPartialFile()
    {
        var (exitCode, _) = await RunAsync(fake: "FAKE_TAR_FAIL");

        Assert.NotEqual(0, exitCode);
        Assert.Empty(Directory.GetFiles(_backups));
        Assert.Equal(StopAndStart, await ComposeCallsAsync());
    }

    [LinuxFact]
    public async Task Backup_EndedByASignal_StillStartsTheServer_AndLeavesNoPartialFile()
    {
        var (exitCode, _) = await RunAsync(fake: "FAKE_TERMINATED");

        Assert.Equal(143, exitCode);
        Assert.Empty(Directory.GetFiles(_backups));
        Assert.Equal(StopAndStart, await ComposeCallsAsync());
    }

    [LinuxFact]
    public async Task Backup_WhoseCleanUpFails_StillStartsTheServer()
    {
        var (exitCode, _) = await RunAsync(fake: "FAKE_UNDELETABLE"); // "rm -f" of the partial file fails: it is a folder

        Assert.NotEqual(0, exitCode);
        Assert.Equal(StopAndStart, await ComposeCallsAsync());
    }

    [LinuxFact]
    public async Task Backup_DeletesPartialFilesOfAnInterruptedBackup()
    {
        var old = Path.Combine(_backups, "mkits-data-2026-01-01_000000.tar.gz.partial");
        await File.WriteAllTextAsync(old, "half");
        File.SetLastWriteTimeUtc(old, DateTime.UtcNow.AddDays(-1));

        var (exitCode, _) = await RunAsync();

        Assert.Equal(0, exitCode);
        Assert.False(File.Exists(old));
        Assert.Single(Directory.GetFiles(_backups));
    }

    [LinuxFact]
    public async Task Backup_WithoutRoom_OrWithoutTheRealVolume_WritesAndDeletesNothing()
    {
        await File.WriteAllTextAsync(Path.Combine(_backups, "mkits-data-2026-01-01_000000.tar.gz"), "good");

        foreach (var fake in new[] { "FAKE_HUGE", "FAKE_NO_VOLUME", "FAKE_NO_DB" })
        {
            var (exitCode, errors) = await RunAsync(keep: "1", fake: fake);

            Assert.NotEqual(0, exitCode);
            Assert.Contains("no backup made", errors, StringComparison.Ordinal);
            Assert.Equal("mkits-data-2026-01-01_000000.tar.gz", Path.GetFileName(Assert.Single(Directory.GetFiles(_backups))));
        }

        Assert.Empty(await ComposeCallsAsync()); // the server was never stopped
    }

    private async Task<string[]> ComposeCallsAsync()
    {
        var log = Path.Combine(_root, "docker.log");
        return File.Exists(log) ? [.. (await File.ReadAllLinesAsync(log)).Where(l => l.StartsWith("compose", StringComparison.Ordinal))] : [];
    }

    private Task<(int ExitCode, string Output)> RunAsync(string keep = "7", string? fake = null)
    {
        var docker = string.Join('\n',
            "#!/bin/sh",
            $"echo \"$*\" >> '{_root}/docker.log'",
            "case \"$1 $2\" in",
            "  'compose stop'|'compose start') exit 0 ;;",
            "  'volume inspect') [ -n \"${FAKE_NO_VOLUME:-}\" ] && exit 1; exit 0 ;;",
            "esac",
            "case \"$*\" in",
            "  *'test -f /data/mkits.db'*) [ -n \"${FAKE_NO_DB:-}\" ] && exit 1; exit 0 ;;",
            "  *'du -sk'*) if [ -n \"${FAKE_HUGE:-}\" ]; then printf '999999999999\\t/data\\n'; else printf '10\\t/data\\n'; fi; exit 0 ;;",
            "  *'tar czf'*) [ -n \"${FAKE_TAR_FAIL:-}\" ] && exit 1",
            "    [ -n \"${FAKE_TERMINATED:-}\" ] && kill -TERM \"$PPID\"",
            "    name=$(echo \"$*\" | sed 's/.*tar czf \\/backup\\/\\([^ ]*\\) .*/\\1/')",
            $"    [ -n \"${{FAKE_UNDELETABLE:-}}\" ] && rm -f '{_backups}/'\"$name\" && mkdir '{_backups}/'\"$name\" && exit 1",
            $"    echo data > '{_backups}/'\"$name\"; exit 0 ;;",
            "esac",
            "exit 9",
            string.Empty);
        var environment = new Dictionary<string, string> { ["KEEP"] = keep };
        if (fake is not null)
        {
            environment[fake] = "1";
        }

        return ShellScript.RunAsync("mkits-backup.sh", [_backups], docker, _root, environment);
    }
}
