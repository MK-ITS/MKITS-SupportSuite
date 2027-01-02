// SPDX-License-Identifier: AGPL-3.0-only
// Copyright (C) MK-ITSolutions and contributors

using System.Diagnostics;
using MKITS.SupportSuite.Server.Tests.TestSupport;

namespace MKITS.SupportSuite.Server.Tests.Deploy;

/// <summary>
/// deploy/docker/mkits-restore.sh against a stand-in for docker whose volume is a folder: nothing is changed unless the
/// archive is good, the current data is saved first, and half-restored data never goes online. CI runs both scripts
/// against the real image as well (job "Docker image").
/// </summary>
public sealed class RestoreScriptTests : IDisposable
{
    private const string Archive = "mkits-data-2026-01-01_000000.tar.gz";

    private readonly string _root = Directory.CreateTempSubdirectory("mkits-restore-").FullName;
    private readonly string _backups;
    private readonly string _volume;

    public RestoreScriptTests()
    {
        _backups = Directory.CreateDirectory(Path.Combine(_root, "backups")).FullName;
        _volume = Directory.CreateDirectory(Path.Combine(_root, "volume")).FullName;
        File.WriteAllText(Path.Combine(Directory.CreateDirectory(Path.Combine(_root, "compose")).FullName, "docker-compose.yml"), "services:");
    }

    public void Dispose() => Directory.Delete(_root, recursive: true);

    [LinuxFact]
    public async Task Restore_ReplacesEverything_AndSavesTheCurrentDataFirst()
    {
        await MakeArchiveAsync();

        var (exitCode, output) = await RunAsync();

        Assert.True(exitCode == 0, output);
        Assert.Equal("old", await File.ReadAllTextAsync(Path.Combine(_volume, "mkits.db")));
        Assert.False(File.Exists(Path.Combine(_volume, "mkits.db-wal"))); // of the newer database: would damage the old one
        ShellScript.AssertForOwnerOnly(Assert.Single(Directory.GetFiles(_backups, "mkits-before-restore-*.tar.gz")));
        Assert.Equal(["compose stop server", "compose up --no-start server", "compose start server"], await ComposeCallsAsync());
    }

    [LinuxFact]
    public async Task Restore_WithoutTheAnswer_ChangesNothing()
    {
        await MakeArchiveAsync();

        var (exitCode, _) = await RunAsync(yes: false, answer: "yes\n");
        Assert.Equal(1, exitCode);
        Assert.Empty(await ComposeCallsAsync());

        (exitCode, var output) = await RunAsync(yes: false, answer: "restore\n");
        Assert.True(exitCode == 0, output);
    }

    [LinuxTheory]
    [InlineData("truncated")]
    [InlineData("no database")]
    [InlineData("missing")]
    public async Task Restore_OfABadArchive_ChangesNothing_AndTheServerIsNotEvenStopped(string what)
    {
        await MakeArchiveAsync(withDatabase: what != "no database");
        var path = Path.Combine(_backups, Archive);
        if (what == "truncated")
        {
            var bytes = await File.ReadAllBytesAsync(path);
            await File.WriteAllBytesAsync(path, bytes[..(bytes.Length / 2)]);
        }
        else if (what == "missing")
        {
            File.Delete(path);
        }

        var (exitCode, output) = await RunAsync();

        Assert.NotEqual(0, exitCode);
        Assert.Contains("nothing was changed", output, StringComparison.Ordinal);
        Assert.Equal("new", await File.ReadAllTextAsync(Path.Combine(_volume, "mkits.db")));
        Assert.Empty(await ComposeCallsAsync());
    }

    [LinuxTheory]
    [InlineData("FAKE_LOOK_FAIL", 125)]
    [InlineData("FAKE_SAVE_FAIL", 3)]
    [InlineData("FAKE_NO_ROOM", 3)]
    public async Task Restore_ThatCannotGoOn_StartsTheServerAgain_WithItsData(string fake, int expected)
    {
        await MakeArchiveAsync();

        var (exitCode, _) = await RunAsync(fake: fake);

        Assert.Equal(expected, exitCode);
        Assert.Equal("new", await File.ReadAllTextAsync(Path.Combine(_volume, "mkits.db")));
        Assert.Equal("compose start server", (await ComposeCallsAsync())[^1]);
    }

    [LinuxFact]
    public async Task Restore_ThatFailsHalfWay_LeavesTheServerStopped_AndNamesTheSavedData()
    {
        await MakeArchiveAsync();

        var (exitCode, output) = await RunAsync(fake: "FAKE_EXTRACT_FAIL");

        Assert.NotEqual(0, exitCode);
        Assert.Contains("FAILED half-way", output, StringComparison.Ordinal);
        Assert.Contains("mkits-before-restore-", output, StringComparison.Ordinal);
        Assert.DoesNotContain("compose start server", await ComposeCallsAsync());
    }

    [LinuxFact]
    public async Task Restore_OfAVolumeWhoseDatabaseIsMissing_SavesWhatIsLeft()
    {
        await MakeArchiveAsync();
        File.Move(Path.Combine(_volume, "mkits.db"), Path.Combine(_volume, "recording.mkrec"));

        var (exitCode, output) = await RunAsync();

        Assert.True(exitCode == 0, output);
        Assert.Single(Directory.GetFiles(_backups, "mkits-before-restore-*.tar.gz"));
    }

    [LinuxFact]
    public async Task Restore_WhileABackupRuns_ChangesNothing()
    {
        await MakeArchiveAsync();
        using var backup = Process.Start(new ProcessStartInfo("flock", [Path.Combine(_root, "compose"), "-c", "echo locked; read -r line"])
        {
            RedirectStandardInput = true,
            RedirectStandardOutput = true,
        })!;
        Assert.Equal("locked", await backup.StandardOutput.ReadLineAsync());

        var (exitCode, output) = await RunAsync();

        backup.StandardInput.Close();
        await backup.WaitForExitAsync();
        Assert.Equal(4, exitCode);
        Assert.Contains("nothing was changed", output, StringComparison.Ordinal);
        Assert.Empty(await ComposeCallsAsync());
    }

    [LinuxFact]
    public async Task Restore_IntoANewServer_OrWithoutSafetyCopy_SavesNothing()
    {
        await MakeArchiveAsync();
        var (exitCode, output) = await RunAsync(fake: "SAFETY_COPY", value: "no");
        Assert.True(exitCode == 0, output);

        File.Delete(Path.Combine(_volume, "mkits.db"));
        (exitCode, output) = await RunAsync();
        Assert.True(exitCode == 0, output);

        Assert.Equal(Archive, Path.GetFileName(Assert.Single(Directory.GetFiles(_backups))));
    }

    /// <summary>An archive with "old" data; the volume then holds "new" data.</summary>
    private async Task MakeArchiveAsync(bool withDatabase = true)
    {
        var source = Directory.CreateDirectory(Path.Combine(_root, "source")).FullName;
        await File.WriteAllTextAsync(Path.Combine(source, withDatabase ? "mkits.db" : "something.txt"), "old");
        using (var tar = Process.Start("tar", ["czf", Path.Combine(_backups, Archive), "-C", source, "."]))
        {
            await tar.WaitForExitAsync();
            Assert.Equal(0, tar.ExitCode);
        }

        await File.WriteAllTextAsync(Path.Combine(_volume, "mkits.db"), "new");
        await File.WriteAllTextAsync(Path.Combine(_volume, "mkits.db-wal"), "new");
    }

    private async Task<string[]> ComposeCallsAsync()
    {
        var log = Path.Combine(_root, "docker.log");
        return File.Exists(log) ? [.. (await File.ReadAllLinesAsync(log)).Where(l => l.StartsWith("compose", StringComparison.Ordinal))] : [];
    }

    private Task<(int ExitCode, string Output)> RunAsync(bool yes = true, string answer = "", string? fake = null, string value = "1")
    {
        var docker = string.Join('\n',
            "#!/bin/sh",
            $"echo \"$*\" >> '{_root}/docker.log'",
            $"volume='{_volume}'",
            $"backups='{_backups}'",
            "case \"$*\" in",
            "  compose*) exit 0 ;;",
            "  *'ls -A /data'*) [ -n \"${FAKE_LOOK_FAIL:-}\" ] && exit 125; ls -A \"$volume\"; exit ;;",
            "  *'df -Pk /data'*) if [ -n \"${FAKE_NO_ROOM:-}\" ]; then echo -1; else echo 999999999; fi; exit 0 ;;",
            "  *'du -sk /data'*) printf '10\\t/data\\n'; exit 0 ;;",
            "  *'tar czf'*) [ -n \"${FAKE_SAVE_FAIL:-}\" ] && exit 1",
            "    name=$(echo \"$*\" | sed 's/.*tar czf \\/backup\\/\\([^ ]*\\) .*/\\1/')",
            "    tar czf \"$backups/$name\" -C \"$volume\" .; exit ;;",
            "  *'tar xzf'*) find \"$volume\" -mindepth 1 -delete",
            "    [ -n \"${FAKE_EXTRACT_FAIL:-}\" ] && exit 1",
            "    for name; do :; done",
            "    tar xzf \"$backups/$name\" -C \"$volume\"; exit ;;",
            "esac",
            "exit 9",
            string.Empty);
        return ShellScript.RunAsync(
            "mkits-restore.sh", yes ? ["--yes", Path.Combine(_backups, Archive)] : [Path.Combine(_backups, Archive)], docker, _root,
            fake is null ? [] : new() { [fake] = value }, answer);
    }
}
