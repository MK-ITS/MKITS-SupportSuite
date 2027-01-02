// SPDX-License-Identifier: AGPL-3.0-only
// Copyright (C) MK-ITSolutions and contributors

using System.Text;
using MKITS.SupportSuite.Agent.Linux.Platform;

namespace MKITS.SupportSuite.Agent.Linux.Tests;

public sealed class ShellTests
{
    [Fact]
    public void AvailableShells_ContainsSh()
    {
        Assert.Contains("sh", new PtyShellHost().AvailableShells);
    }

    [Fact]
    public async Task Shell_RunsOnATerminalOfTheRequestedSize_AndReportsTheExitCode()
    {
        var host = new PtyShellHost();
        var type = host.AvailableShells[0];
        await using var shell = host.Start(type, 100, 30);

        await shell.WriteAsync(Encoding.UTF8.GetBytes("stty size; tty; echo marker-$((6*7)); exit 3\n"), CancellationToken.None);
        var output = await ReadAllAsync(shell.Output);

        Assert.Equal(3, await shell.Exited.WaitAsync(TimeSpan.FromSeconds(10)));
        Assert.Contains("marker-42", output, StringComparison.Ordinal);
        Assert.Contains("30 100", output, StringComparison.Ordinal);
        Assert.Contains("/dev/pts/", output, StringComparison.Ordinal);
    }

    [Fact]
    public async Task Shell_GetsTheConfiguredUmask_NotTheInheritedOne()
    {
        var host = new PtyShellHost(umask: "027"); // the service passes 022; 027 differs from any CI default
        await using var shell = host.Start(host.AvailableShells[0], 80, 24);

        await shell.WriteAsync("echo mask-$(umask); exit 0\n"u8.ToArray(), CancellationToken.None);
        var output = await ReadAllAsync(shell.Output);

        Assert.Equal(0, await shell.Exited.WaitAsync(TimeSpan.FromSeconds(10)));
        Assert.Contains("mask-0027", output, StringComparison.Ordinal);
        Assert.Throws<ArgumentException>(() => new PtyShellHost(umask: "22; rm").Start(host.AvailableShells[0], 80, 24));
    }

    [Fact]
    public async Task Dispose_EndsARunningShell()
    {
        var host = new PtyShellHost();
        var shell = host.Start(host.AvailableShells[0], 80, 24);
        await shell.WriteAsync("sleep 60\n"u8.ToArray(), CancellationToken.None);

        await shell.DisposeAsync();

        Assert.True(shell.Exited.IsCompleted || await Task.WhenAny(shell.Exited, Task.Delay(5000)) == shell.Exited);
    }

    [Fact]
    public async Task Master_IsNotInheritedByOtherPrograms()
    {
        // The service starts the session window as the logged-on user: with the master side of a root shell among its
        // descriptors, that user could have typed into it.
        var host = new PtyShellHost();
        await using var shell = host.Start(host.AvailableShells[0], 80, 24);
        Assert.Contains(Directory.GetFileSystemEntries("/proc/self/fd"), f => new FileInfo(f).LinkTarget?.EndsWith("ptmx", StringComparison.Ordinal) == true);

        using var other = System.Diagnostics.Process.Start(new System.Diagnostics.ProcessStartInfo("/bin/ls", "-l /proc/self/fd") { RedirectStandardOutput = true })!;
        var descriptors = await other.StandardOutput.ReadToEndAsync();

        Assert.Contains("/proc/", descriptors, StringComparison.Ordinal);
        Assert.DoesNotContain("ptmx", descriptors, StringComparison.Ordinal);
    }

    [Fact]
    public async Task Dispose_ProgramInTheBackgroundKeepsTheTerminal_ReadsEndAnyway()
    {
        var host = new PtyShellHost();
        var shell = host.Start(host.AvailableShells[0], 80, 24);
        await shell.WriteAsync("setsid sleep 20 & sleep 0.5; echo rea''dy; exit 0\n"u8.ToArray(), CancellationToken.None);
        var reading = Task.Run(() => ReadAllAsync(shell.Output));
        Assert.Equal(0, await shell.Exited.WaitAsync(TimeSpan.FromSeconds(10)));

        await shell.DisposeAsync();

        Assert.Contains("ready", await reading.WaitAsync(TimeSpan.FromSeconds(5)), StringComparison.Ordinal);
    }

    [Fact]
    public async Task Write_NobodyReads_EndsWithTheShell()
    {
        var host = new PtyShellHost();
        var shell = host.Start(host.AvailableShells[0], 80, 24);
        await shell.WriteAsync("stty raw; echo rea''dy; sleep 60\n"u8.ToArray(), CancellationToken.None);
        await ReadUntilAsync(shell.Output, "ready"); // before that, the terminal throws away what nobody reads

        var writing = shell.WriteAsync(new byte[1024 * 1024], CancellationToken.None);
        await Task.Delay(500);
        Assert.False(writing.IsCompleted);
        await shell.DisposeAsync();

        await Assert.ThrowsAsync<IOException>(() => writing.WaitAsync(TimeSpan.FromSeconds(5)));
    }

    private static async Task ReadUntilAsync(Stream stream, string text)
    {
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(60));
        var output = string.Empty;
        var buffer = new byte[4096];
        while (!output.Contains(text, StringComparison.Ordinal))
        {
            var read = await stream.ReadAsync(buffer, timeout.Token);
            Assert.NotEqual(0, read);
            output += Encoding.UTF8.GetString(buffer, 0, read);
        }
    }

    private static async Task<string> ReadAllAsync(Stream stream)
    {
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(10));
        var output = new StringBuilder();
        var buffer = new byte[4096];
        int read;
        while ((read = await stream.ReadAsync(buffer, timeout.Token)) > 0)
        {
            output.Append(Encoding.UTF8.GetString(buffer, 0, read));
        }

        return output.ToString();
    }
}
