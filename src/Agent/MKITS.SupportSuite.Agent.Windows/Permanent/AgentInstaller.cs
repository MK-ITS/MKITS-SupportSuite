// SPDX-License-Identifier: AGPL-3.0-only
// Copyright (C) MK-ITSolutions and contributors

using System.ComponentModel;
using System.Diagnostics;
using System.Runtime.InteropServices;
using System.Security.Principal;
using System.ServiceProcess;
using MKITS.SupportSuite.Agent.Windows.Platform;
using MKITS.SupportSuite.Common.Timing;
using static MKITS.SupportSuite.Agent.Windows.Native.ServiceNative;

namespace MKITS.SupportSuite.Agent.Windows.Permanent;

/// <summary>Parsed <c>--install</c> arguments.</summary>
internal sealed record InstallArguments(Uri Server, string? Token, bool Reenroll);

/// <summary>
/// Installs or removes the permanent agent (ADR-0022). Must run as Administrator (elevated prompt, software
/// deployment or RMM tool):
/// <code>
/// MKITS-Agent.exe --install --server https://support.example.com --token &lt;enrollment token&gt; [--reenroll]
/// MKITS-Agent.exe --uninstall
/// </code>
/// Exit codes: 0 ok, 2 invalid arguments, 5 not elevated, 6 service error, 7 file error.
/// </summary>
internal static partial class AgentInstaller
{

    public static int Install(string[] args)
    {
        AttachToParentConsole();
        var parsed = ParseInstallArguments(args, File.Exists(AgentPaths.IdentityFile));
        if (parsed is null)
        {
            Console.Error.WriteLine("Usage: MKITS-Agent.exe --install --server https://<host> --token <enrollment token> [--reenroll]");
            Console.Error.WriteLine("The server must use https (http only for localhost). The token is required unless the device is already enrolled.");
            return 2;
        }

        if (!IsElevated())
        {
            Console.Error.WriteLine("Please run this command as Administrator.");
            return 5;
        }

        var stopped = false;
        try
        {
            stopped = true; // asked to stop – also if it is still stopping when an error comes
            StopService();
            CopyExecutable(Environment.ProcessPath ?? throw new IOException("Unknown process path."), AgentPaths.Executable);

            ProtectedFolder.Create(AgentPaths.DataDirectory);

            // The configuration (with the new token) first: if saving it fails, the device keeps its identity and its
            // old configuration and goes on working. The other way round, a failed save left a device without identity
            // and without a token – it could neither connect nor enroll again.
            AgentConfig.Create(parsed.Server, parsed.Token, AgentConfig.Load(AgentPaths.ConfigFile)?.LogLevel).Save(AgentPaths.ConfigFile);
            if (parsed.Reenroll && File.Exists(AgentPaths.IdentityFile))
            {
                File.Delete(AgentPaths.IdentityFile);
            }
            CreateOrKeepService();
            Configure("description", AgentPaths.ServiceName, "Permanent remote maintenance connection to " + parsed.Server.Host);
            Configure("failure", AgentPaths.ServiceName, "reset=", "86400", "actions=", "restart/10000/restart/30000/restart/60000");

            // Recovery also for stops with a non-zero exit code (the service reports internal failures that way); terminal
            // problems such as an invalid token stop with exit code 0 and stay stopped.
            Configure("failureflag", AgentPaths.ServiceName, "1");

            using var controller = new ServiceController(AgentPaths.ServiceName);
            controller.Start();
            controller.WaitForStatus(ServiceControllerStatus.Running, TimeSpan.FromSeconds(30));
        }
        catch (Exception ex) when (ex is Win32Exception or InvalidOperationException or System.ServiceProcess.TimeoutException)
        {
            Console.Error.WriteLine("Service error: " + ex.Message);
            StartAgainAfterFailure(stopped);
            return 6;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            Console.Error.WriteLine("File error: " + ex.Message);
            StartAgainAfterFailure(stopped);
            return 7;
        }
        catch (Exception)
        {
            // Anything else (e.g. DPAPI failing while the configuration is protected): the previous agent runs again,
            // and the error still ends the installation as before.
            StartAgainAfterFailure(stopped);
            throw;
        }

        Console.WriteLine($"The agent is installed and connects to {parsed.Server.Host}. Log: {AgentPaths.LogFile}");
        return 0;
    }

    public static int Uninstall()
    {
        AttachToParentConsole();
        if (!IsElevated())
        {
            Console.Error.WriteLine("Please run this command as Administrator.");
            return 5;
        }

        try
        {
            StopService();
            DeleteServiceIfPresent();
        }
        catch (Exception ex) when (ex is Win32Exception or InvalidOperationException or System.ServiceProcess.TimeoutException)
        {
            Console.Error.WriteLine("Service error: " + ex.Message);
            return 6;
        }

        DeleteDirectory(AgentPaths.DataDirectory);
        DeleteDirectory(AgentPaths.InstallDirectory);
        Console.WriteLine("The agent was removed. Remove the device in the web interface as well (Device administration).");
        return 0;
    }

    /// <summary>Returns <c>null</c> for invalid arguments.</summary>
    internal static InstallArguments? ParseInstallArguments(string[] args, bool alreadyEnrolled)
    {
        ArgumentNullException.ThrowIfNull(args);

        var server = AgentConfig.ParseServer(Value(args, "--server"));
        var token = Value(args, "--token");
        var reenroll = args.Contains("--reenroll", StringComparer.Ordinal);
        if (server is null || token is { Length: > 100 } || (string.IsNullOrWhiteSpace(token) && (!alreadyEnrolled || reenroll)))
        {
            return null;
        }

        return new InstallArguments(server, string.IsNullOrWhiteSpace(token) ? null : token.Trim(), reenroll);
    }

    private static string? Value(string[] args, string name)
    {
        var index = Array.IndexOf(args, name);
        return index >= 0 && index + 1 < args.Length && args[index + 1] is not ("--server" or "--token" or "--reenroll")
            ? args[index + 1]
            : null; // "--token --reenroll": the value is missing, not "--reenroll"
    }

    private static bool IsElevated()
    {
        using var identity = WindowsIdentity.GetCurrent();
        return new WindowsPrincipal(identity).IsInRole(WindowsBuiltInRole.Administrator);
    }

    private static void StopService()
    {
        using var controller = new ServiceController(AgentPaths.ServiceName);
        try
        {
            if (controller.Status != ServiceControllerStatus.Stopped)
            {
                controller.Stop();
                controller.WaitForStatus(ServiceControllerStatus.Stopped, TimeSpan.FromSeconds(30));
            }
        }
        catch (InvalidOperationException)
        {
            // not installed
        }
    }

    /// <summary>
    /// Copies the program next to the installed one first and then swaps it in: a copy that fails half-way (disk full,
    /// a virus scanner holding the file) leaves the installed agent intact instead of a truncated EXE.
    /// The installed EXE can be locked a moment longer than the service runs: the service reports "stopped" before its
    /// process has ended, and its helper and session window only end after it. Tried again for <paramref name="retryFor"/>
    /// (default 20 seconds).
    /// </summary>
    internal static void CopyExecutable(string source, string target, TimeSpan? retryFor = null)
    {
        var giveUpAt = TimeProvider.System.GetSteadyTime() + (retryFor ?? TimeSpan.FromSeconds(20));
        Directory.CreateDirectory(Path.GetDirectoryName(target)!);
        if (string.Equals(Path.GetFullPath(source), Path.GetFullPath(target), StringComparison.OrdinalIgnoreCase))
        {
            return;
        }

        var staged = target + ".new";
        try
        {
            File.Copy(source, staged, overwrite: true);
            while (true)
            {
                try
                {
                    File.Move(staged, target, overwrite: true);
                    break;
                }
                catch (Exception ex) when (ex is IOException or UnauthorizedAccessException && TimeProvider.System.GetSteadyTime() < giveUpAt)
                {
                    Thread.Sleep(TimeSpan.FromMilliseconds(250));
                }
            }
        }
        finally
        {
            if (File.Exists(staged))
            {
                File.Delete(staged);
            }
        }
    }

    /// <summary>
    /// The installation stopped the running agent and then failed: start the installed one again. Otherwise the device
    /// would stay offline until the next reboot (the service's recovery actions only cover crashes, not a requested stop).
    /// </summary>
    private static void StartAgainAfterFailure(bool stopped)
    {
        if (!stopped)
        {
            return;
        }

        try
        {
            using var controller = new ServiceController(AgentPaths.ServiceName);
            if (controller.Status == ServiceControllerStatus.StopPending)
            {
                controller.WaitForStatus(ServiceControllerStatus.Stopped, TimeSpan.FromSeconds(30));
            }

            if (controller.Status == ServiceControllerStatus.Stopped)
            {
                controller.Start();
                controller.WaitForStatus(ServiceControllerStatus.Running, TimeSpan.FromSeconds(30));
                Console.Error.WriteLine("The previously installed agent was started again.");
            }
        }
        catch (Exception ex) when (ex is Win32Exception or InvalidOperationException or System.ServiceProcess.TimeoutException)
        {
            Console.Error.WriteLine("The previously installed agent could not be started again: " + ex.Message);
        }
    }

    private static void CreateOrKeepService()
    {
        var manager = OpenSCManager(null, null, ScManagerAllAccess);
        if (manager == 0)
        {
            throw new Win32Exception(Marshal.GetLastPInvokeError());
        }

        try
        {
            var existing = OpenService(manager, AgentPaths.ServiceName, ServiceAllAccess);
            if (existing != 0)
            {
                _ = CloseServiceHandle(existing); // reinstall / update: same binary path
                return;
            }

            var service = CreateService(
                manager, AgentPaths.ServiceName, AgentPaths.ServiceDisplayName, ServiceAllAccess, ServiceWin32OwnProcess, ServiceAutoStart,
                ServiceErrorNormal, $"\"{AgentPaths.Executable}\" --agent-service", null, 0, null, null, null);
            if (service == 0)
            {
                throw new Win32Exception(Marshal.GetLastPInvokeError());
            }

            _ = CloseServiceHandle(service);
        }
        finally
        {
            _ = CloseServiceHandle(manager);
        }
    }

    private static void DeleteServiceIfPresent()
    {
        var manager = OpenSCManager(null, null, ScManagerAllAccess);
        if (manager == 0)
        {
            throw new Win32Exception(Marshal.GetLastPInvokeError());
        }

        try
        {
            var service = OpenService(manager, AgentPaths.ServiceName, Delete);
            if (service != 0)
            {
                _ = DeleteService(service);
                _ = CloseServiceHandle(service);
            }
        }
        finally
        {
            _ = CloseServiceHandle(manager);
        }
    }

    /// <summary>Moves a file in use to a unique name outside its folder and deletes it at the next reboot.</summary>
    private static void ParkForDeletion(string file, string parkingDirectory)
    {
        var parked = Path.Combine(parkingDirectory, $"mkits-removed-{Guid.NewGuid():N}{Path.GetExtension(file)}");
        try
        {
            File.Move(file, parked);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            parked = file; // another volume, or it cannot be renamed either: deleted in place at the reboot
        }

        _ = MoveFileEx(parked, null, MoveFileDelayUntilReboot);
    }

    /// <summary>Service settings without a dedicated API call here (description, recovery actions) via sc.exe.</summary>
    private static void Configure(params string[] arguments)
    {
        var start = new ProcessStartInfo(Path.Combine(Environment.SystemDirectory, "sc.exe")) { CreateNoWindow = true, UseShellExecute = false };
        foreach (var argument in arguments)
        {
            start.ArgumentList.Add(argument);
        }

        // A failed configuration is a service error (and starts the previous agent again), not a silent success.
        using var process = Process.Start(start) ?? throw new InvalidOperationException("sc.exe could not be started.");
        if (!process.WaitForExit(10_000))
        {
            process.Kill();
            throw new InvalidOperationException($"sc.exe {arguments[0]} did not finish.");
        }

        if (process.ExitCode != 0)
        {
            throw new InvalidOperationException($"sc.exe {arguments[0]} failed with exit code {process.ExitCode}.");
        }
    }

    /// <summary>
    /// Deletes a folder. A file that cannot be deleted now – the running EXE when the uninstall command is the installed
    /// program itself, as in the Intune uninstall command – is moved out of the folder first (a running program can be
    /// renamed) and deleted at the next reboot. Marking it in place instead left it in the folder until then: deployment
    /// tools that detect the agent by that file saw it still installed, and an install before the reboot was deleted by
    /// the pending deletion at the reboot – the service had no program any more.
    /// </summary>
    internal static void DeleteDirectory(string path, string? parkingDirectory = null)
    {
        if (!Directory.Exists(path))
        {
            return;
        }

        foreach (var file in Directory.EnumerateFiles(path, "*", SearchOption.AllDirectories))
        {
            try
            {
                File.Delete(file);
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                ParkForDeletion(file, parkingDirectory ?? Path.GetTempPath());
            }
        }

        foreach (var directory in Directory.EnumerateDirectories(path, "*", SearchOption.AllDirectories).OrderByDescending(d => d.Length).Append(path))
        {
            try
            {
                Directory.Delete(directory);
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                _ = MoveFileEx(directory, null, MoveFileDelayUntilReboot);
            }
        }
    }

    /// <summary>The EXE is a GUI application; show messages in the console it was started from.</summary>
    private static void AttachToParentConsole() => _ = AttachConsole(-1);

    [LibraryImport("kernel32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static partial bool AttachConsole(int processId);
}
