// SPDX-License-Identifier: AGPL-3.0-only
// Copyright (C) MK-ITSolutions and contributors

using MKITS.SupportSuite.Common.Transport;

namespace MKITS.SupportSuite.Common.Tests.Transport;

public sealed class SendGateTests
{
    private static readonly TimeSpan Limit = TimeSpan.FromSeconds(10);

    [Fact]
    public async Task RunAsync_CanceledBeforeItsTurn_SendsNothing()
    {
        using var gate = new SendGate();
        var first = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var running = gate.RunAsync(() => first.Task, CancellationToken.None);
        using var gone = new CancellationTokenSource();
        var sent = false;
        var waiting = gate.RunAsync(
            () =>
            {
                sent = true;
                return Task.CompletedTask;
            },
            gone.Token);

        await gone.CancelAsync();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => waiting.WaitAsync(Limit));
        first.SetResult();
        await running.WaitAsync(Limit);
        await gate.RunAsync(() => Task.CompletedTask, CancellationToken.None).WaitAsync(Limit); // nobody holds the turn

        Assert.False(sent);
    }

    [Fact]
    public async Task RunAsync_CanceledDuringTheSend_TheNextOneWaitsForIt()
    {
        using var gate = new SendGate();
        var first = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        using var gone = new CancellationTokenSource();
        var running = gate.RunAsync(() => first.Task, gone.Token);

        await gone.CancelAsync();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => running.WaitAsync(Limit));
        var next = gate.RunAsync(() => Task.CompletedTask, CancellationToken.None);
        Assert.False(next.IsCompleted);

        first.SetException(new IOException("the canceled send fails after all"));
        await next.WaitAsync(Limit);
    }

    [Fact]
    public async Task RunAsync_SendFails_TheCallerHearsIt_AndTheNextOneRuns()
    {
        using var gate = new SendGate();

        await Assert.ThrowsAsync<IOException>(() => gate.RunAsync(() => Task.FromException(new IOException("gone")), CancellationToken.None));

        await gate.RunAsync(() => Task.CompletedTask, CancellationToken.None).WaitAsync(Limit);
    }
}
