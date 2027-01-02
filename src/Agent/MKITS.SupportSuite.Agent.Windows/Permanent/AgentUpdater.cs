// SPDX-License-Identifier: AGPL-3.0-only
// Copyright (C) MK-ITSolutions and contributors

using System.Diagnostics;
using System.ServiceProcess;
using MKITS.SupportSuite.Agent.Core.Devices;
using MKITS.SupportSuite.Agent.Core.Updates;
using MKITS.SupportSuite.Common;
using MKITS.SupportSuite.Common.Timing;
using MKITS.SupportSuite.Common.Transport;

namespace MKITS.SupportSuite.Agent.Windows.Permanent;

/// <summary>
/// Automatic update of the installed agent (ADR-0023). The service checks the server every few hours; a newer build
/// is applied only if its manifest is signed by the release key compiled into this agent, the file matches the signed
/// SHA-256, and no session is running. The new EXE then replaces the installed one (<c>--apply-update</c>) and the
/// service restarts; if it does not come up or does not connect to the server within <see cref="UpdateHealth.ConnectTimeout"/>,
/// the previous EXE is restored and the build is skipped for a day (ADR-0036).
/// </summary>
internal static class AgentUpdater
{
    public const string Platform = "windows-x64";

    private static readonly TimeSpan FirstCheck = TimeSpan.FromMinutes(5);
    private static readonly TimeSpan Interval = TimeSpan.FromHours(6);
    private static readonly TimeSpan ServiceTimeout = TimeSpan.FromSeconds(60);

    /// <summary>Runs in the service until cancelled.</summary>
    public static async Task RunAsync(Uri server, DeviceAgent agent, CancellationToken cancellationToken)
    {
        using var http = new HttpClient(SystemProxy.CreateHandler()) { Timeout = TimeSpan.FromMinutes(10) };
        var client = new AgentUpdateClient(http, server, Platform, ProductInfo.BuildNumber, ProductInfo.AgentUpdatePublicKey);
        if (!client.Enabled)
        {
            AgentLog.Write("automatic updates disabled (build without release key or local build)");
            return;
        }

        CleanUp();
        await Task.Delay(FirstCheck + Jitter(), cancellationToken).ConfigureAwait(false);
        while (!cancellationToken.IsCancellationRequested)
        {
            try
            {
                if (agent.SessionId is null && await client.CheckAsync(cancellationToken).ConfigureAwait(false) is { } manifest
                    && !UpdateHealth.ShouldSkip(AgentPaths.FailedUpdate, manifest.Build, DateTimeOffset.UtcNow))
                {
                    AgentLog.Write($"update available: {manifest}");
                    Directory.CreateDirectory(AgentPaths.UpdateDirectory);
                    if (!await client.DownloadAsync(manifest, AgentPaths.StagedUpdate, cancellationToken).ConfigureAwait(false))
                    {
                        AgentLog.Write("update download did not match the signed manifest – discarded");
                    }
                    else if (agent.SessionId is not null)
                    {
                        AgentLog.Write("a session started meanwhile – the update waits for the next check");
                    }
                    else
                    {
                        // The updater stops this service. If it is killed before that (a virus scanner), the loop goes on
                        // and the next check tries again.
                        AgentLog.Write("update verified – applying");
                        Process.Start(new ProcessStartInfo(AgentPaths.StagedUpdate, "--apply-update") { UseShellExecute = false, CreateNoWindow = true })?.Dispose();
                    }
                }
            }
            catch (Exception ex) when (!cancellationToken.IsCancellationRequested)
            {
                // Every failure, not only the expected ones: the updater runs unobserved, and an exception escaping it would
                // end it silently – the device would never update again until the service restarts. Next try at the next check.
                AgentLog.Write($"update check failed: {ex.GetType().Name}: {ex.Message}");
            }

            await Task.Delay(Interval + Jitter(), cancellationToken).ConfigureAwait(false);
        }
    }

    /// <summary>
    /// <c>--apply-update</c>: started by the service from the protected update folder. Stops the service, replaces the
    /// installed EXE (keeping the previous one), starts the service and rolls back if it does not reach <i>Running</i>.
    /// </summary>
    public static int Apply()
    {
        AgentLog.Path = AgentPaths.LogFile;
        if (!string.Equals(Environment.ProcessPath, AgentPaths.StagedUpdate, StringComparison.OrdinalIgnoreCase))
        {
            return 2; // only the staged, verified copy may replace the installed agent
        }

        using var service = new ServiceController(AgentPaths.ServiceName);
        var swap = new ExecutableSwap(AgentPaths.Executable, AgentPaths.BackupExecutable);
        try
        {
            if (service.Status != ServiceControllerStatus.Stopped)
            {
                service.Stop();
                service.WaitForStatus(ServiceControllerStatus.Stopped, ServiceTimeout);
            }

            swap.Replace(AgentPaths.StagedUpdate);
            TryDelete(AgentPaths.UpdateConnectedMarker);
            if (TryStart(service) && WaitForConnection())
            {
                AgentLog.Write($"updated to build {ProductInfo.BuildNumber} ({ProductInfo.Version})");
                TryDelete(AgentPaths.BackupExecutable); // only now: the health check is over
                return 0;
            }

            // This process is the new build (started from the staged copy): its build number is the one that failed.
            AgentLog.Write($"build {ProductInfo.BuildNumber} did not start or connect – restoring the previous version");
            UpdateHealth.RecordFailed(AgentPaths.FailedUpdate, ProductInfo.BuildNumber, DateTimeOffset.UtcNow);
            StopService(service);
            swap.Restore();
            var restored = TryStart(service);
            TryDelete(AgentPaths.BackupExecutable);
            return restored ? 3 : 4;
        }
        catch (Exception ex) when (ex is InvalidOperationException or IOException or UnauthorizedAccessException or System.ServiceProcess.TimeoutException)
        {
            AgentLog.Write($"update failed: {ex.GetType().Name}: {ex.Message}");
            try
            {
                swap.Restore();
            }
            catch (Exception restoreError) when (restoreError is IOException or UnauthorizedAccessException)
            {
                AgentLog.Write("restoring the previous version failed: " + restoreError.Message);
            }

            return TryStart(service) ? 5 : 6;
        }
    }

    /// <summary>Waits until the new build reports its first connection to the server (it writes the marker).</summary>
    private static bool WaitForConnection()
    {
        // Not the computer's clock: corrected during these minutes, it would undo a good update.
        var deadline = TimeProvider.System.GetSteadyTime() + UpdateHealth.ConnectTimeout;
        while (TimeProvider.System.GetSteadyTime() < deadline)
        {
            if (UpdateHealth.HasConnected(AgentPaths.UpdateConnectedMarker, ProductInfo.BuildNumber))
            {
                return true;
            }

            Thread.Sleep(TimeSpan.FromSeconds(2));
        }

        return false;
    }

    /// <summary>Returns only once the service has stopped (or cannot be asked to): while it runs, its EXE is locked.</summary>
    private static void StopService(ServiceController service)
    {
        try
        {
            service.Refresh();
            if (service.Status is not (ServiceControllerStatus.Stopped or ServiceControllerStatus.StopPending))
            {
                service.Stop(); // returns once the service has accepted it (StopPending)
            }

            WaitWhileStopping(service);
        }
        catch (InvalidOperationException ex)
        {
            AgentLog.Write($"stopping the service for the rollback failed: {ex.Message}");
        }
    }

    /// <summary>
    /// The service may take longer to stop than the updater waited for it. It can only be started once it has stopped, and
    /// nobody else would: the recovery actions do not cover a requested stop, so the device would stay offline until the
    /// next reboot. This process has nothing else to do – it waits as long as that takes.
    /// </summary>
    private static void WaitWhileStopping(ServiceController service)
    {
        service.Refresh();
        if (service.Status != ServiceControllerStatus.StopPending)
        {
            return;
        }

        AgentLog.Write("the service is still stopping – waiting before it is started again");
        do
        {
            Thread.Sleep(TimeSpan.FromSeconds(2));
            service.Refresh();
        }
        while (service.Status == ServiceControllerStatus.StopPending);
    }

    private static bool TryStart(ServiceController service)
    {
        try
        {
            WaitWhileStopping(service);
            if (service.Status == ServiceControllerStatus.Stopped)
            {
                service.Start();
            }

            service.WaitForStatus(ServiceControllerStatus.Running, ServiceTimeout);
            Thread.Sleep(TimeSpan.FromSeconds(10)); // still running a little later (no immediate crash)?
            service.Refresh();
            return service.Status == ServiceControllerStatus.Running;
        }
        catch (Exception ex) when (ex is InvalidOperationException or System.ServiceProcess.TimeoutException)
        {
            return false;
        }
    }

    /// <summary>
    /// Leftovers of a previous update (the updater cannot delete its own EXE while it runs). The backup of the previous
    /// EXE is deliberately not touched here: the updater may still need it for a rollback while this service starts.
    /// </summary>
    private static void CleanUp()
    {
        TryDelete(AgentPaths.StagedUpdate);
        TryDelete(AgentPaths.StagedUpdate + ".download");
    }

    private static void TryDelete(string file)
    {
        try
        {
            if (File.Exists(file))
            {
                File.Delete(file);
            }
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            // still in use – next time
        }
    }

    /// <summary>Spreads the checks of many devices.</summary>
    private static TimeSpan Jitter() => TimeSpan.FromSeconds(Random.Shared.Next(0, 1800));
}
