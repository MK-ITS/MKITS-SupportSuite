// SPDX-License-Identifier: AGPL-3.0-only
// Copyright (C) MK-ITSolutions and contributors

using System.Diagnostics;
using System.Threading.Channels;

namespace MKITS.SupportSuite.Agent.Linux.Terminal;

/// <summary>
/// The terminal's questions (consent, a new code) and their answers. A blocking <c>Console.ReadLine</c> cannot be
/// cancelled: when the supporter's request was withdrawn (timeout, the supporter left), it went on waiting, swallowed
/// the customer's next answer and kept the next question from appearing. Here one background thread reads the lines,
/// each stamped with the moment it was read; one question at a time owns the terminal, and it takes only a line read
/// after its question was shown – a line typed before (between questions, or completing just as a question starts) is
/// never an answer to it.
/// </summary>
internal sealed class ConsoleLineReader : IDisposable
{
    private readonly Func<string?> _readLine;
    private readonly Func<long> _clock;
    private readonly Channel<Line> _lines = Channel.CreateUnbounded<Line>(new UnboundedChannelOptions { SingleReader = true });
    private readonly SemaphoreSlim _turn = new(1, 1);
    private readonly Lock _gate = new();
    private bool _started;

    /// <param name="readLine">The source of lines (<c>Console.ReadLine</c>; tests pass their own); <c>null</c> = end of input.</param>
    /// <param name="clock">Monotonic timestamps (<see cref="Stopwatch.GetTimestamp"/>; tests pass their own).</param>
    public ConsoleLineReader(Func<string?>? readLine = null, Func<long>? clock = null)
    {
        _readLine = readLine ?? Console.ReadLine;
        _clock = clock ?? Stopwatch.GetTimestamp;
    }

    /// <summary>
    /// Shows a question (<paramref name="ask"/> writes it) once no other question is open, and returns the first line
    /// typed after it appeared; <c>null</c> at the end of input. Cancelled: <paramref name="onWithdrawn"/> still runs
    /// while this question owns the terminal (so its note cannot mix with the next question), then the cancellation
    /// is rethrown.
    /// </summary>
    public async Task<string?> AskAsync(Action ask, CancellationToken cancellationToken, Action? onWithdrawn = null)
    {
        ArgumentNullException.ThrowIfNull(ask);
        await _turn.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            Start();
            ask();
            var shownAt = _clock();
            while (true)
            {
                Line line;
                try
                {
                    line = await _lines.Reader.ReadAsync(cancellationToken).ConfigureAwait(false);
                }
                catch (ChannelClosedException)
                {
                    return null;
                }
                catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
                {
                    onWithdrawn?.Invoke();
                    throw;
                }

                if (line.ReadAt > shownAt)
                {
                    return line.Text;
                }

                // Typed before this question was on the screen: it answers nothing.
            }
        }
        finally
        {
            _turn.Release();
        }
    }

    public void Dispose() => _turn.Dispose();

    private void Start()
    {
        lock (_gate)
        {
            if (_started)
            {
                return;
            }

            _started = true;
        }

        // A background thread: it never keeps the process alive, and a pending read simply ends with it.
        new Thread(ReadLoop) { IsBackground = true, Name = "Terminal input" }.Start();
    }

    private void ReadLoop()
    {
        try
        {
            while (true)
            {
                var text = _readLine();
                var readAt = _clock();
                if (text is null)
                {
                    _lines.Writer.TryComplete(); // end of input: every later question gets null
                    return;
                }

                _lines.Writer.TryWrite(new Line(text, readAt));
            }
        }
        catch (Exception ex) when (ex is IOException or InvalidOperationException)
        {
            _lines.Writer.TryComplete();
        }
    }

    private readonly record struct Line(string Text, long ReadAt);
}
