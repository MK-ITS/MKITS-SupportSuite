// SPDX-License-Identifier: AGPL-3.0-only
// Copyright (C) MK-ITSolutions and contributors

using System.Diagnostics;
using System.Security.Cryptography;
using System.Text;
using MKITS.SupportSuite.Agent.Windows.Permanent;
using MKITS.SupportSuite.Agent.Windows.Platform;

namespace MKITS.SupportSuite.Agent.Windows.Tests;

public sealed class PermanentAgentTests : IDisposable
{
    private readonly string _directory = Path.Combine(Path.GetTempPath(), "mkits-agent-" + Guid.NewGuid().ToString("N"));

    public PermanentAgentTests() => Directory.CreateDirectory(_directory);

    public void Dispose() => Directory.Delete(_directory, recursive: true);

    [Theory]
    [InlineData("https://support.example.com", "https://support.example.com/")]
    [InlineData("https://support.example.com:8443/some/path?x=1", "https://support.example.com:8443/")]
    [InlineData("http://localhost:5080", "http://localhost:5080/")]
    [InlineData("http://support.example.com", null)]
    [InlineData("https://user:pass@support.example.com", null)]
    [InlineData("ftp://support.example.com", null)]
    [InlineData("not a url", null)]
    [InlineData(null, null)]
    public void ParseServer_RequiresHttpsExceptLocalhost(string? input, string? expected) =>
        Assert.Equal(expected, AgentConfig.ParseServer(input)?.ToString());

    [Fact]
    public void ParseInstallArguments_TokenRequiredUnlessEnrolled()
    {
        string[] withToken = ["--install", "--server", "https://support.example.com", "--token", "abc"];
        string[] withoutToken = ["--install", "--server", "https://support.example.com"];
        string[] reenrollWithoutToken = ["--install", "--server", "https://support.example.com", "--reenroll"];

        var parsed = AgentInstaller.ParseInstallArguments(withToken, alreadyEnrolled: false);
        Assert.NotNull(parsed);
        Assert.Equal("abc", parsed.Token);
        Assert.Null(AgentInstaller.ParseInstallArguments(withoutToken, alreadyEnrolled: false));
        Assert.NotNull(AgentInstaller.ParseInstallArguments(withoutToken, alreadyEnrolled: true));
        Assert.Null(AgentInstaller.ParseInstallArguments(reenrollWithoutToken, alreadyEnrolled: true));

        string[] forgottenToken = ["--install", "--server", "https://support.example.com", "--token", "--reenroll"];
        Assert.Null(AgentInstaller.ParseInstallArguments(forgottenToken, alreadyEnrolled: true)); // not the token "--reenroll"
    }

    [Fact]
    public void Dpapi_RoundTrip_AndPurposeSeparatesSecrets()
    {
        var secret = Encoding.UTF8.GetBytes("enrollment token");

        var protectedData = Dpapi.Protect(secret, "a");

        Assert.NotEqual(secret, protectedData);
        Assert.Equal(secret, Dpapi.Unprotect(protectedData, "a"));
        Assert.Throws<CryptographicException>(() => Dpapi.Unprotect(protectedData, "b"));
    }

    [Fact]
    public void AgentConfig_StoresTheTokenOnlyProtected()
    {
        var path = Path.Combine(_directory, "agent.json");

        AgentConfig.Create(new Uri("https://support.example.com/"), "secret-token-value").Save(path);
        var loaded = AgentConfig.Load(path);

        Assert.NotNull(loaded);
        Assert.Equal("secret-token-value", loaded.ReadToken());
        Assert.DoesNotContain("secret-token-value", File.ReadAllText(path), StringComparison.Ordinal);
        Assert.Null(new AgentConfig("https://support.example.com/", null).ReadToken());
    }

    [Fact]
    public void AgentConfig_HeldByAnotherProgram_Throws_InsteadOfLookingNotInstalled()
    {
        // A virus scanner or backup holding agent.json at the service start: the service must fail (and be restarted
        // by its recovery actions), not stop for good as if there were no configuration.
        var path = Path.Combine(_directory, "agent.json");
        Assert.Null(AgentConfig.Load(path));
        AgentConfig.Create(new Uri("https://support.example.com/"), null).Save(path);

        using (new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.None))
        {
            Assert.Throws<IOException>(() => AgentConfig.Load(path));
        }

        Assert.NotNull(AgentConfig.Load(path));
    }

    [Fact]
    public void DeleteDirectory_WithARunningProgram_LeavesNoFolderBehind()
    {
        // "MKITS-Agent.exe --uninstall" runs from the folder it deletes. The running EXE used to stay there until the
        // reboot: Intune's detection rule still found it, and an install before the reboot lost its EXE at the reboot.
        var folder = Directory.CreateTempSubdirectory("mkits-uninstall-").FullName;
        var install = Path.Combine(folder, "Agent");
        var parking = Path.Combine(folder, "parking");
        Directory.CreateDirectory(install);
        Directory.CreateDirectory(parking);
        var program = Path.Combine(install, "MKITS-Agent.exe");
        File.Copy(Path.Combine(Environment.SystemDirectory, "ping.exe"), program);
        File.WriteAllText(Path.Combine(install, "agent.log"), "log");
        using var running = Process.Start(new ProcessStartInfo(program, "-n 60 127.0.0.1") { CreateNoWindow = true, UseShellExecute = false, RedirectStandardOutput = true })!;
        try
        {
            var inUse = Record.Exception(() => File.Delete(program)); // in use, as during the uninstall
            Assert.True(inUse is UnauthorizedAccessException or IOException, $"unexpected: {inUse}");

            AgentInstaller.DeleteDirectory(install, parking);

            Assert.False(Directory.Exists(install));
            var parked = Assert.Single(Directory.GetFiles(parking));
            Assert.StartsWith("mkits-removed-", Path.GetFileName(parked), StringComparison.Ordinal);
            Assert.False(running.HasExited);
        }
        finally
        {
            running.Kill();
            running.WaitForExit();
            Directory.Delete(folder, recursive: true);
        }
    }

    [Fact]
    public void ExecutableSwap_Restore_PutsTheReplacedProgramBack_ButNeverAnOlderLeftover()
    {
        var folder = Directory.CreateTempSubdirectory("mkits-swap-").FullName;
        try
        {
            var installed = Path.Combine(folder, "MKITS-Agent.exe");
            var backup = installed + ".previous";
            var update = Path.Combine(folder, "update.exe");
            File.WriteAllText(installed, "current");
            File.WriteAllText(backup, "two versions ago"); // could not be deleted after an earlier update
            File.WriteAllText(update, "new");

            // The update failed before anything was replaced (the service did not stop in time).
            new ExecutableSwap(installed, backup).Restore();
            Assert.Equal("current", File.ReadAllText(installed));

            var swap = new ExecutableSwap(installed, backup);
            swap.Replace(update);
            Assert.Equal("new", File.ReadAllText(installed));
            swap.Restore();
            Assert.Equal("current", File.ReadAllText(installed));

            // The new program cannot be read: the installed one stays complete.
            Assert.ThrowsAny<IOException>(() => new ExecutableSwap(installed, backup).Replace(Path.Combine(folder, "missing.exe")));
            Assert.Equal("current", File.ReadAllText(installed));
        }
        finally
        {
            Directory.Delete(folder, recursive: true);
        }
    }

    [Fact]
    public void CopyExecutable_ReplacesTheInstalledProgram_AndLeavesNoStagedCopy()
    {
        var folder = Directory.CreateTempSubdirectory("mkits-install-").FullName;
        try
        {
            var source = Path.Combine(folder, "download.exe");
            var target = Path.Combine(folder, "Agent", "MKITS-Agent.exe");
            File.WriteAllText(source, "new");
            Directory.CreateDirectory(Path.GetDirectoryName(target)!);
            File.WriteAllText(target, "old");

            AgentInstaller.CopyExecutable(source, target);

            Assert.Equal("new", File.ReadAllText(target));
            Assert.False(File.Exists(target + ".new"));
        }
        finally
        {
            Directory.Delete(folder, recursive: true);
        }
    }

    [Fact]
    public async Task CopyExecutable_WaitsUntilTheEndingProcessReleasesTheProgram()
    {
        var folder = Directory.CreateTempSubdirectory("mkits-install-").FullName;
        try
        {
            var source = Path.Combine(folder, "download.exe");
            var target = Path.Combine(folder, "MKITS-Agent.exe");
            File.WriteAllText(source, "new");
            File.WriteAllText(target, "old");

            var held = new FileStream(target, FileMode.Open, FileAccess.Read, FileShare.Read);
            var copying = Task.Run(() => AgentInstaller.CopyExecutable(source, target));
            await Task.Delay(700);
            Assert.False(copying.IsCompleted);
            await held.DisposeAsync();
            await copying.WaitAsync(TimeSpan.FromSeconds(15));

            Assert.Equal("new", File.ReadAllText(target));
        }
        finally
        {
            Directory.Delete(folder, recursive: true);
        }
    }

    [Fact]
    public void CopyExecutable_ThatFails_KeepsTheInstalledProgram()
    {
        var folder = Directory.CreateTempSubdirectory("mkits-install-").FullName;
        try
        {
            var source = Path.Combine(folder, "download.exe");
            var target = Path.Combine(folder, "MKITS-Agent.exe");
            File.WriteAllText(source, "new");
            File.WriteAllText(target, "old");

            // The swap fails after the new copy is staged: the installed EXE is held open (a virus scanner, say).
            using (var held = new FileStream(target, FileMode.Open, FileAccess.Read, FileShare.Read))
            {
                var error = Record.Exception(() => AgentInstaller.CopyExecutable(source, target, retryFor: TimeSpan.Zero));
                Assert.True(error is IOException or UnauthorizedAccessException, error?.ToString() ?? "no error");
            }

            Assert.Equal("old", File.ReadAllText(target)); // not truncated: the device keeps a working agent
            Assert.False(File.Exists(target + ".new"));
        }
        finally
        {
            Directory.Delete(folder, recursive: true);
        }
    }
}
