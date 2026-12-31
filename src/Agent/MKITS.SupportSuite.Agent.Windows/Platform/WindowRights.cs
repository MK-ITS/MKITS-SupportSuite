// SPDX-License-Identifier: AGPL-3.0-only
// Copyright (C) MK-ITSolutions and contributors

using System.Runtime.InteropServices;
using System.Security.Principal;
using Microsoft.Win32.SafeHandles;
using static MKITS.SupportSuite.Agent.Windows.Native.NativeMethods;

namespace MKITS.SupportSuite.Agent.Windows.Platform;

/// <summary>
/// Windows ignores injected clicks and keys for windows of programs with more rights (UIPI) without reporting it, not even
/// in the result of <c>SendInput</c>. So the agent looks who owns the window that is about to get them.
/// </summary>
internal static class WindowRights
{
    private static readonly uint Own = LevelOf((uint)Environment.ProcessId) ?? uint.MaxValue;

    public static bool RefusesInput(bool atPointer)
    {
        var window = !atPointer ? GetForegroundWindow() : GetCursorPos(out var position) ? WindowFromPoint(position) : 0;
        return window != 0
            && GetWindowThreadProcessId(window, out var process) != 0
            && process != (uint)Environment.ProcessId
            && LevelOf(process) > Own;
    }

    /// <summary>
    /// The integrity level of a process (0x2000 medium, 0x3000 high: administrator rights, 0x4000 system), or
    /// <c>null</c> if it cannot be told.
    /// </summary>
    internal static uint? LevelOf(uint processId)
    {
        using var process = OpenProcess(ProcessQueryLimitedInformation, false, processId);
        if (process.IsInvalid)
        {
            return null;
        }

        if (!OpenProcessToken(process, TokenQuery, out var token))
        {
            // Every user may look at the program itself, but only programs with the same rights at its token.
            var denied = Marshal.GetLastPInvokeError() == ErrorAccessDenied;
            token.Dispose();
            return denied ? uint.MaxValue : null;
        }

        using (token)
        {
            return LevelOf(token);
        }
    }

    private static unsafe uint? LevelOf(SafeAccessTokenHandle token)
    {
        // TOKEN_MANDATORY_LABEL: a pointer to the SID (behind it in the same buffer) and its attributes.
        var buffer = stackalloc nint[32];
        if (!GetTokenInformation(token, TokenIntegrityLevel, buffer, 32 * sizeof(nint), out _))
        {
            return null;
        }

        var sid = new SecurityIdentifier(buffer[0]).Value; // S-1-16-<level>
        return uint.TryParse(sid.AsSpan(sid.LastIndexOf('-') + 1), System.Globalization.CultureInfo.InvariantCulture, out var level) ? level : null;
    }
}
