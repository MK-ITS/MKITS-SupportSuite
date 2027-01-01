// SPDX-License-Identifier: AGPL-3.0-only
// Copyright (C) MK-ITSolutions and contributors

namespace MKITS.SupportSuite.Agent.Windows.Tests;

internal static class TestFolders
{
    /// <summary>
    /// Deletes a test's folder. A virus scanner may hold a program that was just written there for a moment; that must not
    /// fail the test, or hide why it failed.
    /// </summary>
    public static void Delete(string folder)
    {
        for (var attempt = 1; Directory.Exists(folder); attempt++)
        {
            try
            {
                Directory.Delete(folder, recursive: true);
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                if (attempt == 50)
                {
                    return; // it lies in the temporary folder
                }

                Thread.Sleep(200);
            }
        }
    }
}
