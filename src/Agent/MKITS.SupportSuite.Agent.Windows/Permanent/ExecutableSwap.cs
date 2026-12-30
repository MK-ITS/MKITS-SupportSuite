// SPDX-License-Identifier: AGPL-3.0-only
// Copyright (C) MK-ITSolutions and contributors

namespace MKITS.SupportSuite.Agent.Windows.Permanent;

/// <summary>
/// Replaces the installed EXE for an update and can put the previous one back. Every step writes a copy next to its
/// target and then renames it, so an error in the middle (disk full, a virus scanner) never leaves a truncated program –
/// a device whose agent cannot start any more needs a visit.
/// </summary>
internal sealed class ExecutableSwap(string executable, string backup)
{
    private bool _hasBackup;

    /// <summary>Keeps a copy of the installed EXE, then replaces it with <paramref name="source"/>.</summary>
    public void Replace(string source)
    {
        AgentInstaller.CopyExecutable(executable, backup);
        _hasBackup = true;
        AgentInstaller.CopyExecutable(source, executable);
    }

    /// <summary>
    /// Puts the EXE back that <see cref="Replace"/> kept. Without one, nothing happens: a backup file left by an earlier
    /// update is an older version, and the installed EXE is still the right one.
    /// </summary>
    public void Restore()
    {
        if (_hasBackup)
        {
            AgentInstaller.CopyExecutable(backup, executable);
        }
    }
}
