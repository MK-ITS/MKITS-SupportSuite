// SPDX-License-Identifier: AGPL-3.0-only
// Copyright (C) MK-ITSolutions and contributors

using System.Diagnostics;

namespace MKITS.SupportSuite.Server.Tests.Deploy;

/// <summary>Runs a script of deploy/docker with a stand-in for docker (<c>MKITS_DOCKER</c>).</summary>
internal static class ShellScript
{
    /// <param name="script">File name in deploy/docker.</param>
    /// <param name="arguments">Its arguments.</param>
    /// <param name="docker">Text of the script that stands in for docker.</param>
    /// <param name="root">Folder of the test; "compose" in it is the folder with docker-compose.yml.</param>
    /// <param name="environment">Further environment variables.</param>
    /// <param name="input">What is typed.</param>
    public static async Task<(int ExitCode, string Output)> RunAsync(
        string script, IEnumerable<string> arguments, string docker, string root, Dictionary<string, string> environment, string input = "")
    {
        var path = Path.Combine(root, "docker");
        await File.WriteAllTextAsync(path, docker);
        if (!OperatingSystem.IsWindows()) // always true here: the tests are [LinuxFact]; this tells the platform analyzer
        {
            File.SetUnixFileMode(path, UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute); // written again by the next run
        }

        var start = new ProcessStartInfo("/bin/sh")
        {
            UseShellExecute = false,
            RedirectStandardError = true,
            RedirectStandardOutput = true,
            RedirectStandardInput = true,
        };
        start.ArgumentList.Add(PathOf(script));
        foreach (var argument in arguments)
        {
            start.ArgumentList.Add(argument);
        }

        start.Environment["MKITS_DOCKER"] = path;
        start.Environment["MKITS_DIR"] = Path.Combine(root, "compose");
        foreach (var (name, value) in environment)
        {
            start.Environment[name] = value;
        }

        // A script just written can fail with ETXTBSY while another test forks a process that briefly holds it open.
        for (var attempt = 1; ; attempt++)
        {
            using var process = Process.Start(start)!;
            try
            {
                await process.StandardInput.WriteAsync(input);
                process.StandardInput.Close();
            }
            catch (IOException)
            {
                // it ended without reading
            }

            var errors = process.StandardError.ReadToEndAsync();
            var output = await process.StandardOutput.ReadToEndAsync();
            await process.WaitForExitAsync().WaitAsync(TimeSpan.FromSeconds(30));
            var text = output + await errors;
            if (attempt < 5 && process.ExitCode == 126 && text.Contains("busy", StringComparison.OrdinalIgnoreCase))
            {
                await Task.Delay(100);
                continue;
            }

            return (process.ExitCode, text);
        }
    }

    public static void AssertForOwnerOnly(string path)
    {
        if (!OperatingSystem.IsWindows())
        {
            Assert.Equal(UnixFileMode.UserRead | UnixFileMode.UserWrite, File.GetUnixFileMode(path));
        }
    }

    private static string PathOf(string script)
    {
        var directory = new DirectoryInfo(AppContext.BaseDirectory);
        while (directory is not null && !File.Exists(Path.Combine(directory.FullName, "MKITS.SupportSuite.slnx")))
        {
            directory = directory.Parent;
        }

        return Path.Combine(directory?.FullName ?? throw new InvalidOperationException("repository root not found"), "deploy", "docker", script);
    }
}
