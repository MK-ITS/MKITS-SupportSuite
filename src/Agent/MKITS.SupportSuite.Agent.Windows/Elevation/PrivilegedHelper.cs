// SPDX-License-Identifier: AGPL-3.0-only
// Copyright (C) MK-ITSolutions and contributors

using System.IO.Pipes;
using System.Runtime.InteropServices;
using System.Security.AccessControl;
using System.Security.Principal;
using MKITS.SupportSuite.Agent.Windows.Platform;

namespace MKITS.SupportSuite.Agent.Windows.Elevation;

/// <summary>
/// The privileged helper (<c>--helper &lt;id&gt;</c>): runs as SYSTEM in the customer's console session, started by the
/// temporary service. It captures and injects input on whatever desktop currently receives input – including the
/// secure desktop (UAC prompts) and the lock screen – on behalf of exactly one client process.
/// Hardening: pipe DACL allows only SYSTEM and the customer's account (no network access), only one connection is
/// accepted, the client's process id and start time must match the ones recorded by the elevated installer, and every
/// message is size-checked.
/// </summary>
internal static partial class PrivilegedHelper
{
    public static int Run(string id) => Run(ElevatedSessionConfig.Load(id));

    /// <summary><c>--agent-helper &lt;id&gt;</c>: started on demand by the permanent agent service.</summary>
    public static int RunForAgent(string id) =>
        ElevatedSessionConfig.IsValidId(id) ? Run(ElevatedSessionConfig.Load(id, Permanent.AgentPaths.HelperDirectory(id))) : 10;

    private static int Run(ElevatedSessionConfig config)
    {
        SasClient.CurrentId = config.Id;
        using var pipe = CreatePipe(config);

        // Wait for the client at most two minutes, then give up (the service cleans up).
        using var connectTimeout = new CancellationTokenSource(TimeSpan.FromMinutes(2));
        try
        {
            pipe.WaitForConnectionAsync(connectTimeout.Token).GetAwaiter().GetResult();
        }
        catch (OperationCanceledException)
        {
            return 2;
        }

        if (!GetNamedPipeClientProcessId(pipe.SafePipeHandle, out var clientPid) || clientPid != (uint)config.ClientProcessId
            || !config.ClientIsRunning())
        {
            return 3; // somebody else connected – refuse to serve
        }

        using var shells = new HelperShells(config.ClientProcessId);
        using var screen = new DesktopScreenSource();
        using var screenThread = new DesktopThread(); // the threads stop first: they use the two above
        using var inputThread = new DesktopThread();
        var input = new SendInputInjector();
        var handler = new HelperRequestHandler(screen, input, SasClient.Request, shells);
        var exitCode = new HelperServer(pipe, handler, On(screenThread), On(inputThread)).ServeAsync().GetAwaiter().GetResult();

        // The client may have crashed in the middle of a key press or a drag.
        _ = inputThread.InvokeAsync(() =>
        {
            inputThread.FollowInputDesktop();
            input.ReleaseAll();
            return true;
        }).Wait(TimeSpan.FromSeconds(2));
        return exitCode;
    }

    private static NamedPipeServerStream CreatePipe(ElevatedSessionConfig config)
    {
        var security = new PipeSecurity();
        security.AddAccessRule(new PipeAccessRule(new SecurityIdentifier(WellKnownSidType.LocalSystemSid, null), PipeAccessRights.FullControl, AccessControlType.Allow));
        security.AddAccessRule(new PipeAccessRule(new SecurityIdentifier(config.UserSid), PipeAccessRights.ReadWrite, AccessControlType.Allow));
        security.AddAccessRule(new PipeAccessRule(new SecurityIdentifier(WellKnownSidType.NetworkSid, null), PipeAccessRights.FullControl, AccessControlType.Deny));

        return NamedPipeServerStreamAcl.Create(
            config.PipeName, PipeDirection.InOut, maxNumberOfServerInstances: 1, PipeTransmissionMode.Byte,
            PipeOptions.Asynchronous | PipeOptions.FirstPipeInstance, 0, 0, security);
    }

    /// <summary>Runs work on a thread that follows the input desktop (Default ↔ UAC prompt, lock screen).</summary>
    private static Func<Func<byte[]?>, Task<byte[]?>> On(DesktopThread thread) => work => thread.InvokeAsync(() =>
    {
        thread.FollowInputDesktop();
        return work();
    });

    [LibraryImport("kernel32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static partial bool GetNamedPipeClientProcessId(Microsoft.Win32.SafeHandles.SafePipeHandle pipe, out uint clientProcessId);
}
