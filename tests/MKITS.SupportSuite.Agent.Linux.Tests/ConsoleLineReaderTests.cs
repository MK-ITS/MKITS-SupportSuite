// SPDX-License-Identifier: AGPL-3.0-only
// Copyright (C) MK-ITSolutions and contributors

using System.Collections.Concurrent;
using MKITS.SupportSuite.Agent.Linux.Terminal;

namespace MKITS.SupportSuite.Agent.Linux.Tests;

public sealed class ConsoleLineReaderTests : IDisposable
{
    private static readonly TimeSpan Timeout = TimeSpan.FromSeconds(10);

    private readonly BlockingCollection<(string? Text, long ReadAt)> _typed = [];
    private readonly ConsoleLineReader _reader;
    private long _lastReadAt;

    public ConsoleLineReaderTests() =>
        // The reader thread asks the clock right after a line came in: the test says when that line was read. Every
        // question is shown at 100.
        _reader = new ConsoleLineReader(
            () =>
            {
                var (text, readAt) = _typed.Take();
                Interlocked.Exchange(ref _lastReadAt, readAt);
                return text;
            },
            () => Thread.CurrentThread.Name == "Terminal input" ? Interlocked.Read(ref _lastReadAt) : 100);

    public void Dispose()
    {
        _reader.Dispose();
        _typed.Dispose();
    }

    [Fact]
    public async Task Ask_AQuestionGivenUp_DoesNotSwallowTheAnswerToTheNextOne()
    {
        // The consent question times out before the customer answers.
        var withdrawnNotes = 0;
        using (var withdrawn = new CancellationTokenSource())
        {
            var first = _reader.AskAsync(() => { }, withdrawn.Token, () => withdrawnNotes++);
            await withdrawn.CancelAsync();
            await Assert.ThrowsAnyAsync<OperationCanceledException>(() => first.WaitAsync(Timeout));
        }

        Assert.Equal(1, withdrawnNotes);

        // The supporter asks again: the customer's "y" answers this question.
        var second = _reader.AskAsync(() => { }, CancellationToken.None);
        _typed.Add(("y", 200));

        Assert.Equal("y", await second.WaitAsync(Timeout));
    }

    [Fact]
    public async Task Ask_ALineReadBeforeTheQuestionWasShown_IsNoAnswer()
    {
        // Typed between questions, or completed just as the question started (still in flight): read at 50, the
        // question appears at 100.
        _typed.Add(("y", 50));
        var asked = _reader.AskAsync(() => { }, CancellationToken.None);
        _typed.Add(("n", 150));

        Assert.Equal("n", await asked.WaitAsync(Timeout));
    }

    [Fact]
    public async Task Ask_OneQuestionAtATime_TheNextAppearsOnlyAfterTheFirstIsDone()
    {
        var shown = new ConcurrentQueue<string>();
        var consent = _reader.AskAsync(() => shown.Enqueue("consent"), CancellationToken.None);
        var newCode = _reader.AskAsync(() => shown.Enqueue("new code"), CancellationToken.None);
        await Eventually(() => !shown.IsEmpty);
        Assert.Equal(["consent"], shown);

        _typed.Add(("y", 200));
        Assert.Equal("y", await consent.WaitAsync(Timeout));
        await Eventually(() => shown.Count == 2);
        _typed.Add(("12345678", 300));

        Assert.Equal("12345678", await newCode.WaitAsync(Timeout));
        Assert.Equal(["consent", "new code"], shown);
    }

    [Fact]
    public async Task Ask_EndOfInput_ReturnsNullForEveryQuestion()
    {
        var first = _reader.AskAsync(() => { }, CancellationToken.None);
        _typed.Add((null, 200));

        Assert.Null(await first.WaitAsync(Timeout));
        Assert.Null(await _reader.AskAsync(() => { }, CancellationToken.None).WaitAsync(Timeout));
    }

    private static async Task Eventually(Func<bool> condition)
    {
        for (var i = 0; i < 500 && !condition(); i++)
        {
            await Task.Delay(10);
        }

        Assert.True(condition());
    }
}
