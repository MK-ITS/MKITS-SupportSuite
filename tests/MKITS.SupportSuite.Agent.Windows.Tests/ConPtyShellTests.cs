// SPDX-License-Identifier: AGPL-3.0-only
// Copyright (C) MK-ITSolutions and contributors

using System.Text;
using MKITS.SupportSuite.Agent.Windows.Platform;

namespace MKITS.SupportSuite.Agent.Windows.Tests;

public sealed class ConPtyShellTests
{
    [Fact]
    public void Host_OffersShells_ExactlyWhenWindowsHasPseudoConsoles()
    {
        // The CI runners (Windows Server 2022 and later) have them; Server 2016 would offer none and refuse requests.
        var expected = Environment.OSVersion.Version.Build >= 17763;
        Assert.Equal(expected, ConPtyShell.IsSupported);
        string[] shells = expected ? ["powershell", "cmd"] : [];
        Assert.Equal(shells, new ConPtyShellHost().AvailableShells);
    }

    [Fact]
    public async Task Cmd_RunsCommand_AndReportsExitCode()
    {
        var host = new ConPtyShellHost();
        await using var shell = host.Start("cmd", 120, 30);
        var output = new StringBuilder();
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(60));

        var reader = Task.Run(async () =>
        {
            var buffer = new byte[4096];
            int read;
            while ((read = await shell.Output.ReadAsync(buffer, timeout.Token)) > 0)
            {
                lock (output)
                {
                    output.Append(Encoding.UTF8.GetString(buffer, 0, read));
                }
            }
        });

        // The caret is removed by cmd, so the expected text only appears in the command's output, not in the echoed input.
        await shell.WriteAsync(Encoding.UTF8.GetBytes("echo mkits-^ok\r\n"), timeout.Token);
        while (!Contains(output, "mkits-ok"))
        {
            if (timeout.IsCancellationRequested)
            {
                Assert.Fail($"No expected output. Received: {Snapshot(output)}");
            }

            await Task.Delay(100, CancellationToken.None);
        }

        shell.Resize(100, 40);
        await shell.WriteAsync(Encoding.UTF8.GetBytes("exit 7\r\n"), timeout.Token);

        Assert.Equal(7, await shell.Exited.WaitAsync(timeout.Token));
        await reader.WaitAsync(timeout.Token); // the output ends after the exit (the viewer then gets the exit code)
    }

    [Fact]
    public async Task CtrlC_StopsTheRunningCommand_AndLateResizesDoNoHarm()
    {
        var shell = new ConPtyShellHost().Start("cmd", 120, 30);
        await using (shell)
        {
            var output = new StringBuilder();
            using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(60));
            var reader = Task.Run(async () =>
            {
                var buffer = new byte[4096];
                int read;
                while ((read = await shell.Output.ReadAsync(buffer, timeout.Token)) > 0)
                {
                    lock (output)
                    {
                        output.Append(Encoding.UTF8.GetString(buffer, 0, read));
                    }
                }
            });
            await shell.WriteAsync("ping -t 127.0.0.1\r\n"u8.ToArray(), timeout.Token);
            await WaitForAsync(output, "TTL=", timeout.Token);

            await shell.WriteAsync(new byte[] { 3 }, timeout.Token);
            await Task.Delay(1000, timeout.Token); // Ctrl+C also empties the input
            await shell.WriteAsync("echo after-^ping\r\n"u8.ToArray(), timeout.Token);
            await WaitForAsync(output, "after-ping", timeout.Token);

            await shell.WriteAsync("exit 0\r\n"u8.ToArray(), timeout.Token);
            Assert.Equal(0, await shell.Exited.WaitAsync(timeout.Token));
            for (var i = 0; i < 100; i++)
            {
                shell.Resize(80 + i, 24); // the console is being closed or gone: this used memory that was already freed
            }

            await reader.WaitAsync(timeout.Token);
        }

        shell.Resize(90, 25);
    }

    [Fact]
    public void CommandLines_NameTheProgramsInTheSystemFolder()
    {
        // A bare name is looked up in the folder of the running program first: Downloads, for the ad-hoc client.
        foreach (var commandLine in ConPtyShellHost.CommandLines.Values)
        {
            var program = commandLine.Split('"')[1];
            Assert.True(File.Exists(program), program);
            Assert.StartsWith(Environment.SystemDirectory, program, StringComparison.OrdinalIgnoreCase);
        }
    }

    private static async Task WaitForAsync(StringBuilder output, string text, CancellationToken cancellationToken)
    {
        while (!Contains(output, text))
        {
            if (cancellationToken.IsCancellationRequested)
            {
                Assert.Fail($"No '{text}'. Received: {Snapshot(output)}");
            }

            await Task.Delay(100, CancellationToken.None);
        }
    }

    [Fact]
    public void Host_OffersPowerShellAndCmd_AndRefusesOthers()
    {
        var host = new ConPtyShellHost();

        Assert.Equal(["powershell", "cmd"], host.AvailableShells);
        Assert.Throws<InvalidOperationException>(() => host.Start("bash", 80, 24));
    }

    private static string Snapshot(StringBuilder output)
    {
        lock (output)
        {
            return output.ToString().Replace("\u001b", "<ESC>", StringComparison.Ordinal);
        }
    }

    private static bool Contains(StringBuilder output, string text)
    {
        lock (output)
        {
            return output.ToString().Contains(text, StringComparison.Ordinal);
        }
    }
}
