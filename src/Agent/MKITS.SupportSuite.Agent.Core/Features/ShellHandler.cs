// SPDX-License-Identifier: AGPL-3.0-only
// Copyright (C) MK-ITSolutions and contributors

using System.Collections.Concurrent;
using Google.Protobuf;
using MKITS.SupportSuite.Agent.Core.Sessions;
using MKITS.SupportSuite.Common.Protocol;
using MKITS.SupportSuite.Common.Protocol.V0;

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
/// Flow control: output is read from the shell only while less than <see cref="OutputWindow"/> bytes are
/// unacknowledged by the viewer (<c>ShellAck</c>) – a fast command does not flood a slow viewer (the relay would
/// disconnect it); the shell waits instead, as over SSH.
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
                    await target.Process.WriteAsync(payload.ShellData.Data.Memory, cancellationToken).ConfigureAwait(false);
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
                    await closed.DisposeAsync().ConfigureAwait(false);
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
    }

    /// <summary>Forwards output until the shell exits, then reports the exit code.</summary>
    private async Task PumpAsync(ISessionContext context, string viewerId, string shellId, RunningShell shell)
    {
        var buffer = new byte[OutputChunkSize];
        var token = shell.Stopping.Token;
        try
        {
            long sent = 0;
            while (true)
            {
                await shell.WaitForWindowAsync(sent, token).ConfigureAwait(false);
                var read = await shell.Process.Output.ReadAsync(buffer, token).ConfigureAwait(false);
                if (read <= 0)
                {
                    break;
                }

                await context.SendAsync(viewerId, new SessionPayload
                {
                    ShellData = new ShellData { ShellId = shellId, Data = ByteString.CopyFrom(buffer, 0, read) },
                }, token).ConfigureAwait(false);
                sent += read;
            }

            var exitCode = await shell.Process.Exited.WaitAsync(TimeSpan.FromSeconds(5), token).ConfigureAwait(false);
            await SendExitAsync(context, viewerId, shellId, exitCode, token).ConfigureAwait(false);
        }
        catch (Exception ex) when (ex is OperationCanceledException or IOException or ObjectDisposedException or TimeoutException)
        {
            // closed by the viewer or the session ended
        }
        finally
        {
            if (_shells.TryRemove(Key(viewerId, shellId), out var removed) && ReferenceEquals(removed, shell))
            {
                await shell.Process.DisposeAsync().ConfigureAwait(false);
            }
        }
    }

    private static Task SendExitAsync(ISessionContext context, string viewerId, string shellId, int exitCode, CancellationToken cancellationToken) =>
        context.SendAsync(viewerId, new SessionPayload { ShellExit = new ShellExit { ShellId = shellId, ExitCode = exitCode } }, cancellationToken);

    private static string Key(string viewerId, string shellId) => viewerId + "/" + shellId;

    private static int Clamp(uint value, int min, int max) => (int)Math.Clamp(value, (uint)min, (uint)max);

    private sealed class RunningShell(IShellProcess process) : IAsyncDisposable
    {
        public IShellProcess Process { get; } = process;

        public CancellationTokenSource Stopping { get; } = new();

        public Task? Pump { get; set; }

        private long _acknowledged;
        private TaskCompletionSource _progress = new(TaskCreationOptions.RunContinuationsAsynchronously);

        /// <summary>The viewer processed <paramref name="received"/> output bytes (acknowledgments only move forward).</summary>
        public void Acknowledge(ulong received)
        {
            var value = (long)Math.Min(received, (ulong)long.MaxValue);
            long current;
            while (value > (current = Interlocked.Read(ref _acknowledged)))
            {
                if (Interlocked.CompareExchange(ref _acknowledged, value, current) == current)
                {
                    Interlocked.Exchange(ref _progress, new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously)).TrySetResult();
                    return;
                }
            }
        }

        /// <summary>Waits until less than <see cref="OutputWindow"/> of <paramref name="sent"/> is unacknowledged (no timeout: the shell just waits).</summary>
        public async Task WaitForWindowAsync(long sent, CancellationToken cancellationToken)
        {
            while (sent - Interlocked.Read(ref _acknowledged) >= OutputWindow)
            {
                var progress = Volatile.Read(ref _progress);
                if (sent - Interlocked.Read(ref _acknowledged) < OutputWindow)
                {
                    break;
                }

                await progress.Task.WaitAsync(cancellationToken).ConfigureAwait(false);
            }
        }

        public async ValueTask DisposeAsync()
        {
            await Stopping.CancelAsync().ConfigureAwait(false);
            await Process.DisposeAsync().ConfigureAwait(false);
            if (Pump is { } pump)
            {
                await pump.ConfigureAwait(false);
            }

            Stopping.Dispose();
        }
    }
}
