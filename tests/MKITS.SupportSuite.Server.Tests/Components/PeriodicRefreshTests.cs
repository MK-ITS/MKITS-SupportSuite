// SPDX-License-Identifier: AGPL-3.0-only
// Copyright (C) MK-ITSolutions and contributors

using MKITS.SupportSuite.Server.Components.Shared;

namespace MKITS.SupportSuite.Server.Tests.Components;

public sealed class PeriodicRefreshTests
{
    [Fact]
    public async Task Start_ReloadsRepeatedly_AndAFailedTickDoesNotStopIt()
    {
        var calls = 0;
        var reachedThree = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        using var refresh = new PeriodicRefresh(TimeSpan.FromMilliseconds(10), () =>
        {
            if (Interlocked.Increment(ref calls) == 3)
            {
                reachedThree.TrySetResult();
            }

            return calls == 1 ? Task.FromException(new InvalidOperationException("database busy")) : Task.CompletedTask;
        });

        refresh.Start();
        refresh.Start(); // a second start does not run a second loop

        await reachedThree.Task.WaitAsync(TimeSpan.FromSeconds(10), TestContext.Current.CancellationToken);
    }

    [Fact]
    public async Task Dispose_StopsTheReloads()
    {
        var calls = 0;
        var refresh = new PeriodicRefresh(TimeSpan.FromMilliseconds(10), () =>
        {
            Interlocked.Increment(ref calls);
            return Task.CompletedTask;
        });
        refresh.Start();
        refresh.Dispose();
        var afterDispose = Volatile.Read(ref calls);

        await Task.Delay(100, TestContext.Current.CancellationToken);

        Assert.InRange(Volatile.Read(ref calls), afterDispose, afterDispose + 1); // at most a tick already under way
    }
}
