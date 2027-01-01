// SPDX-License-Identifier: AGPL-3.0-only
// Copyright (C) MK-ITSolutions and contributors

namespace MKITS.SupportSuite.Agent.Windows.Elevation;

/// <summary>
/// The helper's side of the pipe. Input is carried out while a picture is being captured and encoded, on a thread of its
/// own: on a slow computer a picture takes a tenth of a second and more, and every key and mouse movement waited for one.
/// </summary>
/// <param name="pipe">The connected pipe.</param>
/// <param name="handler">Carries the requests out.</param>
/// <param name="onScreenThread">Runs everything but input; one request after the other, answers in request order.</param>
/// <param name="onInputThread">Runs input.</param>
/// <param name="finishTimeout">How long a request that is under way may take at the end; default <see cref="FinishTimeout"/>.</param>
internal sealed class HelperServer(
    Stream pipe, HelperRequestHandler handler, Func<Func<byte[]?>, Task<byte[]?>> onScreenThread, Func<Func<byte[]?>, Task<byte[]?>> onInputThread,
    TimeSpan? finishTimeout = null)
{
    /// <summary>The client sends its next request after the answer; more than a few waiting is a misbehaving client.</summary>
    private const int MaxWaiting = 64;

    /// <summary>A graphics driver that hangs for longer must not keep the process alive.</summary>
    private static readonly TimeSpan FinishTimeout = TimeSpan.FromSeconds(10);

    private readonly TaskCompletionSource<int> _failed = new(TaskCreationOptions.RunContinuationsAsynchronously);
    private Task _answers = Task.CompletedTask; // never faulted
    private int _waiting;

    /// <summary>
    /// Serves until the client leaves or misbehaves; the exit code of the process. A picture that is still being captured
    /// is waited for: the caller closes the screen next.
    /// </summary>
    public async Task<int> ServeAsync()
    {
        try
        {
            return await ReadAsync().ConfigureAwait(false);
        }
        finally
        {
            await _answers.WaitAsync(finishTimeout ?? FinishTimeout).ConfigureAwait(ConfigureAwaitOptions.SuppressThrowing);
        }
    }

    private async Task<int> ReadAsync()
    {
        while (true)
        {
            var reading = HelperProtocol.ReadAsync(pipe, CancellationToken.None);
            _ = await Task.WhenAny(reading, _failed.Task).ConfigureAwait(false);
            if (_failed.Task.IsCompleted) // also if more has arrived already: nothing after a malformed request is carried out
            {
                _ = reading.ContinueWith(static t => t.Exception, CancellationToken.None, TaskContinuationOptions.OnlyOnFaulted, TaskScheduler.Default);
                return await _failed.Task.ConfigureAwait(false);
            }

            byte[]? message;
            try
            {
                message = await reading.ConfigureAwait(false);
            }
            catch (Exception ex) when (ex is IOException or InvalidDataException)
            {
                return 4;
            }

            if (message is null || (HelperRequest)message[0] == HelperRequest.Shutdown)
            {
                return 0; // client gone, or done – the session is over
            }

            if (HelperRequestHandler.IsInput(message))
            {
                try
                {
                    _ = await onInputThread(() => handler.Handle(message)).ConfigureAwait(false);
                }
                catch (Exception ex) when (IsMalformed(ex))
                {
                    return 5;
                }

                continue;
            }

            if (Volatile.Read(ref _waiting) >= MaxWaiting)
            {
                await _answers.ConfigureAwait(false);
            }

            Interlocked.Increment(ref _waiting);
            _answers = AnswerAsync(_answers, message);
        }
    }

    /// <summary>Never throws; a failure ends <see cref="ReadAsync"/>.</summary>
    private async Task AnswerAsync(Task previous, byte[] message)
    {
        await previous.ConfigureAwait(false);
        try
        {
            if (await onScreenThread(() => handler.Handle(message)).ConfigureAwait(false) is { } response)
            {
                await HelperProtocol.WriteAsync(pipe, response, CancellationToken.None).ConfigureAwait(false);
            }
        }
        catch (Exception ex) when (IsMalformed(ex))
        {
            _failed.TrySetResult(5);
        }
        catch (Exception ex) when (ex is IOException or ObjectDisposedException)
        {
            _failed.TrySetResult(4);
        }
        catch (Exception ex)
        {
            _failed.TrySetException(ex);
        }
        finally
        {
            Interlocked.Decrement(ref _waiting);
        }
    }

    private static bool IsMalformed(Exception ex) => ex is InvalidDataException or EndOfStreamException or ArgumentException;
}
