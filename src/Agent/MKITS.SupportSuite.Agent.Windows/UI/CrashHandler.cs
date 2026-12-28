// SPDX-License-Identifier: AGPL-3.0-only
// Copyright (C) MK-ITSolutions and contributors

using MKITS.SupportSuite.Agent.Windows.Permanent;

namespace MKITS.SupportSuite.Agent.Windows.UI;

/// <summary>
/// Last resort for exceptions no handler caught. Several have been found and fixed (connections breaking while the
/// client sends); this keeps the next one from looking like a crash to the customer.
/// </summary>
internal static class CrashHandler
{
    /// <summary>
    /// For the windows (ad-hoc client, session window): an exception in a button, timer or other event handler shows a
    /// short message, and the program goes on – instead of WinForms' dialog with a stack trace and "Continue/Quit".
    /// Call before the first window is created.
    /// </summary>
    public static void InstallForWindows()
    {
        Application.SetUnhandledExceptionMode(UnhandledExceptionMode.CatchException);
        Application.ThreadException += (_, e) =>
        {
            try
            {
                AgentLog.Write($"unexpected error: {e.Exception}");
                MessageBox.Show(UiText.Format("Error_Unexpected", e.Exception.Message), UiText.Get("App_Title"), MessageBoxButtons.OK, MessageBoxIcon.Warning);
            }
            catch (Exception)
            {
                // The last resort must not throw itself; the program goes on.
            }
        };
        InstallForProcess();
    }

    /// <summary>
    /// Any process: an exception on a background thread still ends it (nothing is left to rely on), but it is written to
    /// the agent log first (installed agent; the ad-hoc client has no log file) – otherwise only an entry in the Windows
    /// event log told an admin why the service stopped.
    /// </summary>
    public static void InstallForProcess() =>
        AppDomain.CurrentDomain.UnhandledException += (_, e) => AgentLog.Write($"fatal error: {e.ExceptionObject}");
}
