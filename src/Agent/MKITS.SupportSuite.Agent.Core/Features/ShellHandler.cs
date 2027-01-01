// SPDX-License-Identifier: AGPL-3.0-only
// Copyright (C) MK-ITSolutions and contributors

using System.Collections.Concurrent;
using Google.Protobuf;
using MKITS.SupportSuite.Agent.Core.Sessions;
using MKITS.SupportSuite.Common.Protocol;
using MKITS.SupportSuite.Common.Protocol.V0;
using MKITS.SupportSuite.Common.Transport;

namespace MKITS.SupportSuite.Agent.Core.Features;

/// <summary>A running shell attached to a pseudo terminal (Windows: ConPTY, Linux: PTY).</summary>
public interface IShellProcess : IAsyncDisposable
{
    /// <summary>Terminal output (UTF-8 with VT sequences). Returns 0 bytes when the shell exited.</summary>
    Stream Output { get; }

    Task WriteAsync(ReadOnlyMemory<byte> input, CancellationToken cancellationToken);

    void Resize(int columns, int rows);

    /// <summary>Completes with the exit code.</summary>
    Task<int> Exited { get; }
}

/// <summary>Starts shells on the platform.</summary>
public interface IShellHost
{
    /// <summary>Shell types this platform offers, e.g. <c>powershell</c>, <c>cmd</c> or <c>bash</c>, <c>sh</c>. The first is the default.</summary>
    IReadOnlyList<string> AvailableShells { get; }

    /// <summary>Starts a shell with this host's rights (user rights, or administrator/root for an elevated host).</summary>
    IShellProcess Start(string type, int columns, int rows);
}

/// <summary>
/// Remote shell (docs/protocol.md §5, channel SHELL): opens shells on request of a viewer, pipes input and output,
/// reports the exit code and closes all shells of a viewer when it leaves. Only shell types the platform offers can
/// be started – the viewer can never choose an arbitrary program. <c>ShellOpen.elevated</c> selects
/// <paramref name="elevatedHost"/> (ADR-0028); without one – or without a normal <paramref name="host"/> – such
/// requests are refused (exit code -1). Administrator shells also need the viewer's
/// <see cref="ViewerPermissions.ShellAdmin"/> permission (ADR-0029); a refused request is never downgraded.
/// Flow control: output is read from the shell only while the viewer acknowledges it (<c>ShellAck</c>) – a fast command
/// does not flood a slow viewer (the relay would disconnect it); the shell waits instead, as over SSH. How much may be
/// on the way follows the link, at most <see cref="OutputWindow"/>: on a slow one Ctrl+C otherwise showed seconds later.
/// </summary>
/// <param name="host">Shells with the rights of the logged-on user; <c>null</c> if this handler only serves elevated shells.</param>
/// <param name="elevatedHost">Administrator/root shells; <c>null</c> if this agent cannot elevate (right now).</param>
/// <param name="hostIsAdmin">
/// <paramref name="host"/> runs with administrator rights too (the Linux service: root), so its shells need the
/// permission as well.
/// </param>
public sealed class ShellHandler(IShellHost? host, IShellHost? elevatedHost = null, bool hostIsAdmin = false) : ISessionChannelHandler, IAsyncDisposable
{
    internal const int MaxShellsPerViewer = 3;
    internal const int OutputChunkSize = 16 * 1024;
    /// <summary>Largest <c>ShellData</c> accepted as input; the browser viewer splits a larger paste (<c>SHELL_INPUT_CHUNK</c>).</summary>
    internal const int MaxInputSize = 64 * 1024;

    /// <summary>Most output bytes sent ahead of the viewer's acknowledgment.</summary>
    internal const long OutputWindow = 512 * 1024;

    /// <summary>
    /// The viewer acknowledges in steps of 64 KiB: with a smaller window both sides would wait for each other for ever.
    /// </summary>
    internal const long MinOutputWindow = (64 * 1024) + OutputChunkSize;

    /// <summary>The window until something is known about the link.</summary>
    internal const long StartOutputWindow = 128 * 1024;

    /// <summary>Most input bytes that wait for a program which does not read them; more of it ends the shell.</summary>
    internal const long MaxPendingInput = 8 * 1024 * 1024;

    /// <summary>
    /// How long output may stay away after the shell exited before it counts as complete: a program started in the
    /// background can keep the terminal open for ever.
    /// </summary>
    internal static readonly TimeSpan DrainTime = TimeSpan.FromSeconds(2);

    /// <summary>The shell ended without an exit code (128 + SIGHUP, "hung up").</summary>
    private const int HungUp = 129;

    private readonly ConcurrentDictionary<string, RunningShell> _shells = new(StringComparer.Ordinal);

    public async Task HandleAsync(ISessionContext context, string viewerId, SessionPayload payload, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(context);
        ArgumentNullException.ThrowIfNull(payload);

        switch (payload.BodyCase)
        {
            case SessionPayload.BodyOneofCase.ShellOpen:
                await OpenAsync(context, viewerId, payload.ShellOpen, cancellationToken).ConfigureAwait(false);
                break;
            case SessionPayload.BodyOneofCase.ShellData when payload.ShellData.Data.Length <= MaxInputSize:
                if (_shells.TryGetValue(Key(viewerId, payload.ShellData.ShellId), out var target))
                {
                    target.Enqueue(payload.ShellData.Data.Memory);
                }

                break;
            case SessionPayload.BodyOneofCase.ShellResize:
                if (_shells.TryGetValue(Key(viewerId, payload.ShellResize.ShellId), out var resized))
                {
                    resized.Process.Resize(Clamp(payload.ShellResize.Cols, 20, 500), Clamp(payload.ShellResize.Rows, 5, 200));
                }

                break;
            case SessionPayload.BodyOneofCase.ShellAck:
                if (_shells.TryGetValue(Key(viewerId, payload.ShellAck.ShellId), out var acknowledged))
                {
                    acknowledged.Acknowledge(payload.ShellAck.Received);
                }

                break;
            case SessionPayload.BodyOneofCase.ShellExit:
                // The viewer closed the terminal: terminate the shell.
                if (_shells.TryRemove(Key(viewerId, payload.ShellExit.ShellId), out var closed))
                {
                    _ = closed.DisposeAsync().AsTask(); // can take seconds: mouse, screen and other shells must not wait
                }

                break;
            default:
                break;
        }
    }

    public void OnViewerGone(string viewerId)
    {
        foreach (var key in _shells.Keys.Where(k => k.StartsWith(viewerId + "/", StringComparison.Ordinal)).ToList())
        {
            if (_shells.TryRemove(key, out var shell))
            {
                _ = shell.DisposeAsync().AsTask();
            }
        }
    }

    public async ValueTask DisposeAsync()
    {
        foreach (var key in _shells.Keys.ToList())
        {
            if (_shells.TryRemove(key, out var shell))
            {
                await shell.DisposeAsync().ConfigureAwait(false);
            }
        }
    }

    private async Task OpenAsync(ISessionContext context, string viewerId, ShellOpen open, CancellationToken cancellationToken)
    {
        var shellId = open.ShellId;
        var selected = open.Elevated ? elevatedHost : host;
        if ((open.Elevated || hostIsAdmin) && !context.PermissionsOf(viewerId).HasFlag(ViewerPermissions.ShellAdmin))
        {
            selected = null; // no "admin shell" permission for this device
        }

        var available = selected?.AvailableShells ?? [];
        var type = string.IsNullOrEmpty(open.Type) ? (available.Count > 0 ? available[0] : null) : open.Type;
        var key = Key(viewerId, shellId);
        var perViewer = _shells.Keys.Count(k => k.StartsWith(viewerId + "/", StringComparison.Ordinal));

        if (selected is null || string.IsNullOrEmpty(shellId) || shellId.Length > 64 || _shells.ContainsKey(key) || perViewer >= MaxShellsPerViewer
            || type is null || !available.Contains(type, StringComparer.Ordinal))
        {
            await SendExitAsync(context, viewerId, shellId, -1, cancellationToken).ConfigureAwait(false);
            return;
        }

        IShellProcess process;
        try
        {
            process = selected.Start(type, Clamp(open.Cols, 20, 500), Clamp(open.Rows, 5, 200));
        }
        catch (Exception ex) when (ex is IOException or InvalidOperationException or System.ComponentModel.Win32Exception or PlatformNotSupportedException)
        {
            await SendExitAsync(context, viewerId, shellId, -1, cancellationToken).ConfigureAwait(false);
            return;
        }

        var shell = new RunningShell(process);
        _shells[key] = shell;
        shell.Pump = PumpAsync(context, viewerId, shellId, shell);
        shell.Input = shell.WriteInputAsync();
    }

    /// <summary>Forwards output until the shell exits, then reports the exit code.</summary>
    private async Task PumpAsync(ISessionContext context, string viewerId, string shellId, RunningShell shell)
    {
        var buffer = new byte[OutputChunkSize];
        var token = shell.Stopping.Token;
        try
        {
            long afterExit = 0;
            while (true)
            {
                // Once the shell has exited only a remainder is left, which goes out without waiting for the viewer – unless
                // a program in the background goes on writing: that must not keep the terminal open.
                await shell.WaitForWindowAsync(token).ConfigureAwait(false);
                var exited = shell.Process.Exited.IsCompleted;
                if (exited && afterExit >= OutputWindow)
                {
                    break;
                }

                var read = await ReadAsync(shell.Process, buffer, token).ConfigureAwait(false);
                if (read <= 0)
                {
                    break;
                }

                shell.Window.Sending(read);
                await context.SendAsync(viewerId, new SessionPayload
                {
                    ShellData = new ShellData { ShellId = shellId, Data = ByteString.CopyFrom(buffer, 0, read) },
                }, token).ConfigureAwait(false);
                afterExit += exited ? read : 0;
            }

            int exitCode;
            try
            {
                exitCode = await shell.Process.Exited.WaitAsync(TimeSpan.FromSeconds(5), token).ConfigureAwait(false);
            }
            catch (TimeoutException)
            {
                exitCode = HungUp; // it closed its terminal but goes on: over for the viewer, and stopped below
            }

            await SendExitAsync(context, viewerId, shellId, exitCode, token).ConfigureAwait(false);
        }
        catch (Exception ex) when (ex is OperationCanceledException or IOException or ObjectDisposedException)
        {
            // Closed by the viewer or the session ended – unless the shell itself failed: then the viewer hears of it.
            if (shell.Overflowed || !token.IsCancellationRequested)
            {
                await SendExitAsync(context, viewerId, shellId, HungUp, CancellationToken.None).ConfigureAwait(false);
            }
        }
        finally
        {
            // Only this shell: the viewer may have closed it and opened another one with the same id.
            if (_shells.TryRemove(KeyValuePair.Create(Key(viewerId, shellId), shell)))
            {
                shell.StopInput();
                await shell.Process.DisposeAsync().ConfigureAwait(false);
            }
        }
    }

    /// <summary>
    /// The next output; 0 when there is none any more. A read of a pseudo terminal cannot always be canceled, so this
    /// stops waiting for it instead.
    /// </summary>
    private static async Task<int> ReadAsync(IShellProcess process, byte[] buffer, CancellationToken cancellationToken)
    {
        var read = process.Output.ReadAsync(buffer, cancellationToken).AsTask();
        if (await Task.WhenAny(read, process.Exited).WaitAsync(cancellationToken).ConfigureAwait(false) != read)
        {
            try
            {
                return await read.WaitAsync(DrainTime, cancellationToken).ConfigureAwait(false);
            }
            catch (TimeoutException)
            {
                return 0;
            }
        }

        return await read.ConfigureAwait(false);
    }

    private static Task SendExitAsync(ISessionContext context, string viewerId, string shellId, int exitCode, CancellationToken cancellationToken) =>
        context.SendAsync(viewerId, new SessionPayload { ShellExit = new ShellExit { ShellId = shellId, ExitCode = exitCode } }, cancellationToken);

    private static string Key(string viewerId, string shellId) => viewerId + "/" + shellId;

    private static int Clamp(uint value, int min, int max) => (int)Math.Clamp(value, (uint)min, (uint)max);

    private sealed class RunningShell(IShellProcess process) : IAsyncDisposable
    {
        public IShellProcess Process { get; } = process;

        public CancellationTokenSource Stopping { get; } = new();

        public AdaptiveWindow Window { get; } = new(MinOutputWindow, StartOutputWindow, OutputWindow);

        public Task? Pump { get; set; }

        public Task? Input { get; set; }

        /// <summary>The program did not read its input, and too much of it was waiting.</summary>
        public bool Overflowed { get; private set; }

        /// <summary>
        /// Input waits here, not in the receive loop: writing blocks while the program does not read or while its own
        /// output is held back, and the acknowledgment that lets the output go on arrives through that very loop.
        /// </summary>
        private readonly System.Threading.Channels.Channel<ReadOnlyMemory<byte>> _input =
            System.Threading.Channels.Channel.CreateUnbounded<ReadOnlyMemory<byte>>(new() { SingleReader = true });

        private long _pendingInput;

        private TaskCompletionSource _progress = new(TaskCreationOptions.RunContinuationsAsynchronously);

        public void Enqueue(ReadOnlyMemory<byte> data)
        {
            if (Interlocked.Add(ref _pendingInput, data.Length) > MaxPendingInput)
            {
                // Leaving some of it out could turn it into a different command.
                Overflowed = true;
                Stopping.Cancel();
                return;
            }

            _input.Writer.TryWrite(data);
        }

        public void StopInput() => _input.Writer.TryComplete();

        public async Task WriteInputAsync()
        {
            try
            {
                await foreach (var data in _input.Reader.ReadAllAsync(Stopping.Token).ConfigureAwait(false))
                {
                    await Process.WriteAsync(data, Stopping.Token).ConfigureAwait(false);
                    Interlocked.Add(ref _pendingInput, -data.Length);
                }
            }
            catch (Exception ex) when (ex is OperationCanceledException or IOException or ObjectDisposedException)
            {
                // the shell ended; the pump reports it
            }
        }

        /// <summary>The viewer processed <paramref name="received"/> output bytes (acknowledgments only move forward).</summary>
        public void Acknowledge(ulong received)
        {
            if (Window.Acknowledge(received))
            {
                Interlocked.Exchange(ref _progress, new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously)).TrySetResult();
            }
        }

        /// <summary>
        /// Waits until more output may be sent (no timeout: the shell just waits) or the shell has exited.
        /// </summary>
        public async Task WaitForWindowAsync(CancellationToken cancellationToken)
        {
            while (!Window.CanSend(OutputChunkSize) && !Process.Exited.IsCompleted)
            {
                var progress = Volatile.Read(ref _progress);
                if (Window.CanSend(OutputChunkSize))
                {
                    break;
                }

                await Task.WhenAny(progress.Task, Process.Exited).WaitAsync(cancellationToken).ConfigureAwait(false);
            }
        }

        public async ValueTask DisposeAsync()
        {
            StopInput();
            await Stopping.CancelAsync().ConfigureAwait(false);
            await Process.DisposeAsync().ConfigureAwait(false);
            if (Pump is { } pump)
            {
                await pump.ConfigureAwait(false);
            }

            // Not disposed: a write that hangs may still hold it, and a source without a timer needs no disposal.
        }
    }
}
