// SPDX-License-Identifier: AGPL-3.0-only
// Copyright (C) MK-ITSolutions and contributors

using System.Diagnostics;
using MKITS.SupportSuite.Agent.Windows.Platform;

namespace MKITS.SupportSuite.Agent.Windows.Tests;

public sealed class PowerRequestTests
{
    private const string Reason = "MKITS SupportSuite: a supporter is connected";

    [Fact]
    public async Task Request_IsKnownToWindows_UntilItIsDisposed()
    {
        using (var request = PowerRequest.Create())
        {
            Assert.NotNull(request);
            var listed = await RequestsAsync();
            Assert.Equal(2, listed.Split(Reason).Length - 1); // DISPLAY and SYSTEM
        }

        Assert.DoesNotContain(Reason, await RequestsAsync(), StringComparison.Ordinal);
    }

    /// <summary>Needs administrator rights, as on the CI machine.</summary>
    private static async Task<string> RequestsAsync()
    {
        using var process = Process.Start(new ProcessStartInfo("powercfg.exe", "/requests") { RedirectStandardOutput = true, UseShellExecute = false })!;
        var output = await process.StandardOutput.ReadToEndAsync();
        await process.WaitForExitAsync();
        Assert.True(process.ExitCode == 0, output);
        return output;
    }
}
