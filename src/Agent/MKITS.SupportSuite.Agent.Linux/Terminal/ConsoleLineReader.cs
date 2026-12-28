// SPDX-License-Identifier: AGPL-3.0-only
// Copyright (C) MK-ITSolutions and contributors

using System.Threading.Channels;

namespace MKITS.SupportSuite.Agent.Linux.Terminal;

/// <summary>
/// Reads the terminal's lines on one background thread, so a question can be given up. A blocking
/// <c>Console.ReadLine</c> cannot be cancelled: when the supporter's request was withdrawn (timeout, the supporter
/// left), it went on waiting, swallowed the customer's next answer, and kept the next question from appearing.
/// </summary>
internal sealed class ConsoleLineReader
{
    private readonly Func<string?> _readLine;
    private readonly Channel<string> _lines = Channel.CreateUnbounded<string>(new UnboundedChannelOptions { SingleReader = true });
    private readonly Lock _gate = new();
    private bool _started;

    /// <param name="readLine">The source of lines (<c>Console.ReadLine</c>; tests pass their own); <c>null</c> = end of input.</param>
    public ConsoleLineReader(Func<string?>? readLine = null) => _readLine = readLine ?? Console.ReadLine;

    /// <summary>
    /// The next line the user types after this call; lines typed while nothing was asked are skipped (they belong to
    /// no question). <c>null</c> at the end of input.
    /// </summary>
    public async Task<string?> ReadLineAsync(CancellationToken cancellationToken)
    {
        Start();
        while (_lines.Reader.TryRead(out _))
        {
            // typed while nothing was asked
        }

        try
        {
            return await _lines.Reader.ReadAsync(cancellationToken).ConfigureAwait(false);
        }
        catch (ChannelClosedException)
        {
            return null;
        }
    }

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
                var line = _readLine();
                if (line is null)
                {
                    _lines.Writer.TryComplete(); // end of input: every later question gets null
                    return;
                }

                _lines.Writer.TryWrite(line);
            }
        }
        catch (Exception ex) when (ex is IOException or InvalidOperationException)
        {
            _lines.Writer.TryComplete();
        }
    }
}
