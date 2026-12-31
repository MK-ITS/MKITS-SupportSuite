// SPDX-License-Identifier: AGPL-3.0-only
// Copyright (C) MK-ITSolutions and contributors

using MKITS.SupportSuite.Agent.Core.Features;

namespace MKITS.SupportSuite.Agent.Core.Tests;

public sealed class KeepAwakeHandlerTests
{
    private static readonly TimeSpan Long = TimeSpan.FromMinutes(5);
    private static readonly TimeSpan Short = TimeSpan.FromMilliseconds(30);

    private readonly RecordingContext _context = new();
    private int _asked;
    private int _released;

    [Fact]
    public async Task Viewers_AreConnected_HoldsOnce_AndReleasesAfterTheLastOne()
    {
        using var handler = new KeepAwakeHandler(HoldAsync, Short);

        await handler.OnViewerReadyAsync(_context, "v1", CancellationToken.None);
        await handler.OnViewerReadyAsync(_context, "v2", CancellationToken.None);
        await Eventually(() => _asked == 1);
        handler.OnViewerGone("v1");
        handler.OnViewerGone("v1");
        await Task.Delay(200);
        Assert.Equal(0, _released);

        handler.OnViewerGone("v2");
        await Eventually(() => _released == 1);
        Assert.Equal(1, _asked);
    }

    [Fact]
    public async Task ViewerComesBack_StaysAwakeWithoutAskingAgain()
    {
        using var handler = new KeepAwakeHandler(HoldAsync, TimeSpan.FromMilliseconds(300));
        await handler.OnViewerReadyAsync(_context, "v1", CancellationToken.None);
        await Eventually(() => _asked == 1);

        handler.OnViewerGone("v1"); // connection lost
        await handler.OnViewerReadyAsync(_context, "v1", CancellationToken.None);
        await Task.Delay(600);

        Assert.Equal((1, 0), (_asked, _released));
    }

    [Fact]
    public async Task ViewerLeavesWhileAsking_IsReleasedAnyway()
    {
        var answer = new TaskCompletionSource<IDisposable?>(TaskCreationOptions.RunContinuationsAsynchronously);
        using var handler = new KeepAwakeHandler(() => answer.Task, Short);
        await handler.OnViewerReadyAsync(_context, "v1", CancellationToken.None);
        handler.OnViewerGone("v1");
        await Task.Delay(200);

        answer.SetResult(new Hold(this));

        await Eventually(() => _released == 1);
    }

    [Fact]
    public async Task NotPossible_TriesAgainWithTheNextViewer()
    {
        var handler = new KeepAwakeHandler(
            () =>
            {
                Interlocked.Increment(ref _asked);
                throw new InvalidOperationException("no such service");
            },
            Long);
        await handler.OnViewerReadyAsync(_context, "v1", CancellationToken.None);
        await Eventually(() => _asked == 1);
        await Task.Delay(100);

        await handler.OnViewerReadyAsync(_context, "v2", CancellationToken.None);

        await Eventually(() => _asked == 2);
        handler.Dispose();
    }

    [Fact]
    public async Task Dispose_ReleasesAtOnce()
    {
        var handler = new KeepAwakeHandler(HoldAsync, Long);
        await handler.OnViewerReadyAsync(_context, "v1", CancellationToken.None);
        await Eventually(() => _asked == 1);
        await Task.Delay(100);

        handler.Dispose();

        Assert.Equal(1, _released);
    }

    private Task<IDisposable?> HoldAsync()
    {
        Interlocked.Increment(ref _asked);
        return Task.FromResult<IDisposable?>(new Hold(this));
    }

    private static async Task Eventually(Func<bool> condition)
    {
        for (var i = 0; i < 500 && !condition(); i++)
        {
            await Task.Delay(20);
        }

        Assert.True(condition());
    }

    private sealed class Hold(KeepAwakeHandlerTests test) : IDisposable
    {
        public void Dispose() => Interlocked.Increment(ref test._released);
    }
}
