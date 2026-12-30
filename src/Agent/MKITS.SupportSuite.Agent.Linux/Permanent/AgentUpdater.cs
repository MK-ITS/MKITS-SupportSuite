// SPDX-License-Identifier: AGPL-3.0-only
// Copyright (C) MK-ITSolutions and contributors

using System.Diagnostics;
using System.Runtime.InteropServices;
using MKITS.SupportSuite.Agent.Core.Devices;
using MKITS.SupportSuite.Agent.Core.Updates;
using MKITS.SupportSuite.Common;
using MKITS.SupportSuite.Common.Transport;

namespace MKITS.SupportSuite.Agent.Linux.Permanent;

/// <summary>
/// Automatic update of the installed Linux agent (ADR-0023, ADR-0025). Same rules as on Windows: checked every few
/// hours, applied only if the manifest is signed by the release key compiled into this agent, the package matches the
/// signed SHA-256, and no session is running. The verified package is installed by the package manager in a transient
/// systemd unit – outside this service's control group, so stopping the service during the upgrade (the package's
/// postinst restarts it) does not kill the installation. The same unit keeps a copy of the program folder and restores
/// it if the installation fails or the new build does not connect within <see cref="UpdateHealth.ConnectTimeout"/>; a
/// build that failed that way is skipped for a day (ADR-0036).
/// </summary>
internal static class AgentUpdater
{
    /// <summary>Update channel of the Debian package for this architecture (server: <c>/api/agent-updates/linux-x64-deb</c>).</summary>
    public static string Channel { get; } = ChannelFor(RuntimeInformation.ProcessArchitecture);

    private static readonly TimeSpan FirstCheck = TimeSpan.FromMinutes(5);
    private static readonly TimeSpan Interval = TimeSpan.FromHours(6);

    /// <summary>Runs in the service until cancelled.</summary>
    public static async Task RunAsync(Uri server, DeviceAgent agent, CancellationToken cancellationToken)
    {
        using var http = new HttpClient(SystemProxy.CreateHandler()) { Timeout = TimeSpan.FromMinutes(10) };
        var client = new AgentUpdateClient(http, server, Channel, ProductInfo.BuildNumber, ProductInfo.AgentUpdatePublicKey);
        if (!client.Enabled)
        {
            AgentLog.Write("automatic updates disabled (build without release key or local build)");
            return;
        }

        TryDelete(AgentPaths.StagedUpdate);
        try
        {
            await Task.Delay(FirstCheck + Jitter(), cancellationToken).ConfigureAwait(false);
            while (!cancellationToken.IsCancellationRequested)
            {
                await CheckOnceAsync(client, agent, cancellationToken).ConfigureAwait(false);
                await Task.Delay(Interval + Jitter(), cancellationToken).ConfigureAwait(false);
            }
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            // service stopping
        }
    }

    internal static string ChannelFor(Architecture architecture) => architecture == Architecture.Arm64 ? "linux-arm64-deb" : "linux-x64-deb";

    private static async Task CheckOnceAsync(AgentUpdateClient client, DeviceAgent agent, CancellationToken cancellationToken)
    {
        try
        {
            if (agent.SessionId is not null || await client.CheckAsync(cancellationToken).ConfigureAwait(false) is not { } manifest
                || UpdateHealth.ShouldSkip(AgentPaths.FailedUpdate, manifest.Build, DateTimeOffset.UtcNow))
            {
                return;
            }

            AgentLog.Write($"update available: {manifest}");
            Directory.CreateDirectory(AgentPaths.UpdateDirectory, UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute);
            if (!await client.DownloadAsync(manifest, AgentPaths.StagedUpdate, cancellationToken).ConfigureAwait(false))
            {
                AgentLog.Write("update download did not match the signed manifest – discarded");
                return;
            }

            if (agent.SessionId is not null)
            {
                return; // a session started meanwhile – next time
            }

            AgentLog.Write("update verified – installing");
            if (!StartInstallation(AgentPaths.StagedUpdate, manifest.Build))
            {
                TryDelete(AgentPaths.StagedUpdate);
            }
        }
        catch (Exception ex) when (!cancellationToken.IsCancellationRequested)
        {
            // Every failure, not only the expected ones: the updater runs unobserved, and an exception escaping it would
            // end it silently – the device would never update again until the service restarts. Next try at the next check.
            AgentLog.Write($"update check failed: {ex.GetType().Name}: {ex.Message}");
        }
    }

    /// <summary>
    /// Runs in the transient unit: copies the program folder, installs the package (apt resolves new dependencies; the
    /// postinst restarts the service), waits for the new build to connect, and otherwise restores the copy and restarts
    /// the service. <c>--reinstall</c> makes the retry of a rolled-back build unpack it again. Only a build that installed
    /// but did not connect is recorded as failed – a failed apt run is simply tried again at the next check, and if it
    /// changed nothing (the package lock was held, no network for a dependency), the running service is left alone.
    /// Arguments: <c>$1</c> package, <c>$2</c> build. After a rollback, dpkg still lists the new version; the next update or a manual install puts that right.
    /// </summary>
    internal static readonly string InstallScript = string.Join('\n',
        "set -u",
        "package=\"$1\"; build=\"$2\"",

        // Overridable only for the tests, which run the script against a temporary folder and stand-ins.
        $"install=${{MKITS_INSTALL:-{AgentPaths.InstallDirectory}}}; backup=${{MKITS_BACKUP:-{AgentPaths.UpdateBackup}}}",
        $"marker=${{MKITS_MARKER:-{AgentPaths.UpdateConnectedMarker}}}; failed=${{MKITS_FAILED:-{AgentPaths.FailedUpdate}}}",
        $"apt=${{MKITS_APT:-/usr/bin/apt-get}}; systemctl=${{MKITS_SYSTEMCTL:-systemctl}}; wait=${{MKITS_WAIT:-{(int)UpdateHealth.ConnectTimeout.TotalSeconds}}}",
        "rm -rf \"$backup\" && cp -a \"$install\" \"$backup\" || { rm -rf \"$backup\"; echo 'could not copy the program folder - not updating'; exit 1; }",
        "rm -f \"$marker\"",
        // --reinstall: after a rollback dpkg still lists this version, and a plain install would then unpack nothing.
        "if \"$apt\" install --reinstall -y -q -o DPkg::Lock::Timeout=300 -o Dpkg::Options::=--force-confold \"$package\"; then",
        "  i=0; while [ \"$i\" -lt \"$wait\" ]; do",
        "    if [ \"$(head -n 1 \"$marker\" 2>/dev/null)\" = \"$build\" ]; then rm -rf \"$backup\"; echo \"updated to build $build\"; exit 0; fi",
        "    sleep 1; i=$((i + 1))",
        "  done",
        "  echo \"build $build did not connect - restoring the previous version\"",
        "  printf '%s\\n%s\\n' \"$build\" \"$(date -u +%Y-%m-%dT%H:%M:%SZ)\" > \"$failed\"",
        "elif diff -r \"$backup\" \"$install\" > /dev/null 2>&1; then",
        "  rm -rf \"$backup\"; echo \"installing build $build failed - nothing was changed\"; exit 1",
        "else",
        "  echo \"installing build $build failed - restoring the previous version\"",
        "fi",
        $"\"$systemctl\" stop {AgentPaths.ServiceName}",

        // The new files are only moved aside until the copy is complete: with a full disk, a device with the new build is
        // better than one without a program.
        "rm -rf \"$install.failed\"",
        "if [ -e \"$install\" ]; then mv \"$install\" \"$install.failed\"; fi", // a failed installation may have removed it
        "if [ ! -e \"$install\" ] && cp -a \"$backup\" \"$install\"; then rm -rf \"$backup\" \"$install.failed\"",
        "elif [ -d \"$install.failed\" ]; then echo 'could not restore the previous version'; rm -rf \"$install\"; mv \"$install.failed\" \"$install\"; fi",
        $"\"$systemctl\" start {AgentPaths.ServiceName}",
        "exit 1");

    /// <summary>
    /// <c>systemd-run --unit=mkits-agent-update-&lt;build&gt; --collect /bin/sh -c &lt;script&gt; mkits-update &lt;package&gt; &lt;build&gt;</c>
    /// (internal for tests).
    /// </summary>
    internal static ProcessStartInfo InstallCommand(string package, long build)
    {
        var start = new ProcessStartInfo("systemd-run") { UseShellExecute = false, RedirectStandardError = true, RedirectStandardOutput = true };
        foreach (var argument in new[]
        {
            $"--unit=mkits-agent-update-{build}", "--collect", "--quiet",
            "--setenv=DEBIAN_FRONTEND=noninteractive",
            "/bin/sh", "-c", InstallScript, "mkits-update", package, build.ToString(System.Globalization.CultureInfo.InvariantCulture),
        })
        {
            start.ArgumentList.Add(argument);
        }

        return start;
    }

    private static bool StartInstallation(string package, long build)
    {
        try
        {
            using var process = Process.Start(InstallCommand(package, build));
            if (process is null)
            {
                return false;
            }

            var error = process.StandardError.ReadToEndAsync();
            _ = process.StandardOutput.ReadToEndAsync();
            if (!process.WaitForExit(TimeSpan.FromSeconds(30)) || process.ExitCode != 0)
            {
                AgentLog.Write("could not start the package installation: " + error.GetAwaiter().GetResult().Trim());
                return false;
            }

            AgentLog.Write($"package installation started (unit mkits-agent-update-{build}; log: journalctl -u mkits-agent-update-{build})");
            return true;
        }
        catch (Exception ex) when (ex is System.ComponentModel.Win32Exception or InvalidOperationException)
        {
            AgentLog.Write("systemd-run not available: " + ex.Message);
            return false;
        }
    }

    private static void TryDelete(string file)
    {
        try
        {
            File.Delete(file);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            // next time
        }
    }

    /// <summary>Spreads the checks of many devices.</summary>
    private static TimeSpan Jitter() => TimeSpan.FromSeconds(Random.Shared.Next(0, 1800));
}
