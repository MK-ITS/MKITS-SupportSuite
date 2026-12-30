// SPDX-License-Identifier: AGPL-3.0-only
// Copyright (C) MK-ITSolutions and contributors

using MKITS.SupportSuite.Agent.Core.Sessions;
using MKITS.SupportSuite.Agent.Linux.Gui;
using MKITS.SupportSuite.Agent.Linux.Platform;
using MKITS.SupportSuite.Common.Protocol.V0;

namespace MKITS.SupportSuite.Agent.Linux.Tests;

public sealed class AdHocSessionHostTests
{
    [Fact]
    public async Task EndAsync_WhileTheDesktopStillAsksWhatToShare_StartsNoSession()
    {
        // "End session" had no session to end yet: once the sharing dialog was answered, the client connected all the same.
        var asking = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var ui = new StatusUi();
        var options = new AgentSessionOptions
        {
            ServerUri = new Uri("https://support.example.test/"),
            Code = "12345678",
            Machine = new MachineInfo { MachineName = "pc" },
            Platform = "linux",
        };
        await using var host = new AdHocSessionHost(
            options,
            async cancellationToken =>
            {
                asking.SetResult();
                await Task.Delay(Timeout.Infinite, cancellationToken);
                throw new InvalidOperationException("never reached");
            },
            ui,
            []);

        var run = host.RunAsync(CancellationToken.None);
        await asking.Task.WaitAsync(TimeSpan.FromSeconds(10));
        await host.EndAsync(CancellationToken.None);

        Assert.Null(await run.WaitAsync(TimeSpan.FromSeconds(10)));
        Assert.Equal(AgentStatus.Ended, Assert.Single(ui.Statuses));
        Assert.Null(host.Context);
        Assert.False(host.WasConnected);
    }

    private sealed class StatusUi : IAgentUserInterface
    {
        public List<AgentStatus> Statuses { get; } = [];

        public Task<bool> RequestConsentAsync(ConsentPrompt prompt, CancellationToken cancellationToken) => Task.FromResult(false);

        public void OnStatusChanged(AgentStatus status, string? detail) => Statuses.Add(status);

        public void OnSupportersChanged(IReadOnlyList<string> displayNames)
        {
        }

        public void OnSecurityCode(string supporterDisplayName, string securityCode)
        {
        }
    }
}
