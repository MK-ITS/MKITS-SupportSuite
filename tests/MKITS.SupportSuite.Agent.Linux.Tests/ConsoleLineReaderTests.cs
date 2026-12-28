// SPDX-License-Identifier: AGPL-3.0-only
// Copyright (C) MK-ITSolutions and contributors

using System.Collections.Concurrent;
using MKITS.SupportSuite.Agent.Linux.Terminal;

namespace MKITS.SupportSuite.Agent.Linux.Tests;

public sealed class ConsoleLineReaderTests : IDisposable
{
    private static readonly TimeSpan Timeout = TimeSpan.FromSeconds(10);

    private readonly BlockingCollection<string?> _typed = [];
    private readonly ConsoleLineReader _reader;

    public ConsoleLineReaderTests() => _reader = new ConsoleLineReader(() => _typed.Take());

    public void Dispose() => _typed.Dispose();

    [Fact]
    public async Task ReadLine_AQuestionGivenUp_DoesNotSwallowTheAnswerToTheNextOne()
    {
        // The consent question times out before the customer answers.
        using (var withdrawn = new CancellationTokenSource())
        {
            var first = _reader.ReadLineAsync(withdrawn.Token);
            await withdrawn.CancelAsync();
            await Assert.ThrowsAnyAsync<OperationCanceledException>(() => first.WaitAsync(Timeout));
        }

        // The supporter asks again: the customer's "y" answers this question.
        var second = _reader.ReadLineAsync(CancellationToken.None);
        _typed.Add("y");

        Assert.Equal("y", await second.WaitAsync(Timeout));
    }

    [Fact]
    public async Task ReadLine_LinesTypedWhileNothingWasAsked_AreSkipped()
    {
        var first = _reader.ReadLineAsync(CancellationToken.None);
        _typed.Add("12345678");
        Assert.Equal("12345678", await first.WaitAsync(Timeout));

        _typed.Add("y"); // typed between questions: it belongs to none
        while (_typed.Count > 0)
        {
            await Task.Delay(10); // the reader thread took it ...
        }

        await Task.Delay(300); // ... and handed it on

        var next = _reader.ReadLineAsync(CancellationToken.None);
        _typed.Add("n");
        Assert.Equal("n", await next.WaitAsync(Timeout));
    }

    [Fact]
    public async Task ReadLine_EndOfInput_ReturnsNullForEveryQuestion()
    {
        var first = _reader.ReadLineAsync(CancellationToken.None);
        _typed.Add(null);

        Assert.Null(await first.WaitAsync(Timeout));
        Assert.Null(await _reader.ReadLineAsync(CancellationToken.None).WaitAsync(Timeout));
    }
}
