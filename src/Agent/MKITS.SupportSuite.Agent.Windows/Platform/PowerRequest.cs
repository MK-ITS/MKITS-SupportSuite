// SPDX-License-Identifier: AGPL-3.0-only
// Copyright (C) MK-ITSolutions and contributors

using System.Runtime.InteropServices;
using Microsoft.Win32.SafeHandles;
using static MKITS.SupportSuite.Agent.Windows.Native.NativeMethods;

namespace MKITS.SupportSuite.Agent.Windows.Platform;

/// <summary>
/// Asks Windows to stay awake and keep the screen on until it is disposed (<c>powercfg /requests</c> shows it with its
/// reason). It ends with the process as well. The user's own actions – sleep, closing the lid, locking – still work, and
/// so does an automatic lock by policy.
/// </summary>
internal sealed class PowerRequest : IDisposable
{
    private readonly SafeFileHandle _handle;

    private PowerRequest(SafeFileHandle handle) => _handle = handle;

    /// <summary>For <see cref="Core.Features.KeepAwakeHandler"/>.</summary>
    public static Task<IDisposable?> HoldAsync() => Task.FromResult<IDisposable?>(Create());

    public static unsafe PowerRequest? Create()
    {
        SafeFileHandle handle;
        fixed (char* reason = "MKITS SupportSuite: a supporter is connected")
        {
            var context = new ReasonContext { Flags = PowerRequestContextSimpleString, Reason = (nint)reason };
            handle = PowerCreateRequest(&context);
        }

        if (handle.IsInvalid)
        {
            handle.Dispose();
            return null;
        }

        // Each may be refused on its own (e.g. the screen for a service); the other one still helps.
        _ = PowerSetRequest(handle, PowerRequestSystemRequired);
        _ = PowerSetRequest(handle, PowerRequestDisplayRequired);

        // A request keeps the screen on but does not turn it on; this counts as activity once.
        _ = SetThreadExecutionState(ExecutionStateSystemRequired | ExecutionStateDisplayRequired);
        return new PowerRequest(handle);
    }

    public void Dispose() => _handle.Dispose();
}
