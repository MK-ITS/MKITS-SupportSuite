// SPDX-License-Identifier: AGPL-3.0-only
// Copyright (C) MK-ITSolutions and contributors

using System.Diagnostics;
using System.Security.Principal;
using MKITS.SupportSuite.Agent.Core.Features;
using MKITS.SupportSuite.Agent.Windows.Elevation;
using MKITS.SupportSuite.Agent.Windows.Platform;
using MKITS.SupportSuite.Common.Protocol.V0;
using MKITS.SupportSuite.Common.Timing;

namespace MKITS.SupportSuite.Agent.Windows.Permanent;

/// <summary>
/// Screen capture and input for the agent service, which runs in session 0 and cannot see the desktop itself
/// (ADR-0022). The privileged helper (<c>--agent-helper</c>, the same code as in the elevated ad-hoc mode) is started
/// as SYSTEM in the active console session <b>only while a session needs it</b>, and replaced when the console
/// session changes (fast user switching, RDP to console). Ctrl+Alt+Del requests of the helper are served here.
/// </summary>
internal sealed class OnDemandHelper : IScreenSource, IInputInjector, IDisposable
{
    private static readonly TimeSpan ConnectTimeout = TimeSpan.FromSeconds(15);
    private static readonly TimeSpan RetryDelay = TimeSpan.FromSeconds(3);

    /// <summary>
    /// How long a caller waits for a helper that is starting (normally about a second). It goes on in the background
    /// after that; callers that waited longer would hold up the service's connection, input is handled there.
    /// </summary>
    internal static readonly TimeSpan StartWait = TimeSpan.FromSeconds(5);

    private readonly Lock _gate = new();
    private readonly Func<uint> _consoleSession;
    private readonly Func<Running?> _start;
    private readonly TimeSpan _startWait;
    private Running? _running;
    private Task<Running?>? _starting;
    private long _waitUntil; // Environment.TickCount64: a corrected clock must not make callers wait longer
    private DateTimeOffset _lastFailure; // steady time
    private bool _disposed;

    public OnDemandHelper()
        : this(() => ConsoleSessionLauncher.ActiveSessionId, StartInConsole)
    {
    }

    /// <summary>For tests.</summary>
    internal OnDemandHelper(Func<uint> consoleSession, Func<Running?> start, TimeSpan? startWait = null)
    {
        _consoleSession = consoleSession;
        _start = start;
        _startWait = startWait ?? StartWait;
    }

    public IReadOnlyList<MonitorDescriptor> GetMonitors() => Helper()?.GetMonitors() ?? [];

    public EncodedFrame? Capture(uint monitorId, int quality, CancellationToken cancellationToken) =>
        Helper()?.Capture(monitorId, quality, cancellationToken);

    /// <summary>A replaced helper (new console session) starts its streams with a keyframe on its own.</summary>
    public IReadOnlyCollection<VideoCodec> StreamCodecs => Helper()?.StreamCodecs ?? [];

    public EncodedFrame? CaptureStream(uint monitorId, string streamKey, VideoCodec codec, int quality, bool keyframe, CancellationToken cancellationToken) =>
        Helper()?.CaptureStream(monitorId, streamKey, codec, quality, keyframe, cancellationToken);

    public void ReleaseStream(string streamKey)
    {
        HelperClient? client;
        lock (_gate)
        {
            client = _running?.Client; // never start a helper just to release a stream
        }

        client?.ReleaseStream(streamKey);
    }

    public void MovePointer(int x, int y) => Helper()?.MovePointer(x, y);

    public void SetButton(PointerButtons button, bool down) => Helper()?.SetButton(button, down);

    public void Wheel(int deltaX, int deltaY) => Helper()?.Wheel(deltaX, deltaY);

    public void Key(string code, bool down) => Helper()?.Key(code, down);

    public void Text(string text) => Helper()?.Text(text);

    public void Special(SpecialKeyKind kind) => Helper()?.Special(kind);

    /// <summary>The session ended: stop the helper (it is started again for the next session).</summary>
    public void Release()
    {
        Running? running;
        Task<Running?>? starting;
        lock (_gate)
        {
            running = _running;
            _running = null;
            starting = _starting;
            _starting = null;
        }

        running?.Stop();
        _ = starting?.ContinueWith(static t => t.Result?.Stop(), CancellationToken.None, TaskContinuationOptions.None, TaskScheduler.Default);
    }

    public void Dispose()
    {
        lock (_gate)
        {
            _disposed = true;
        }

        Release();
    }

    /// <summary>A connected helper in the current console session, started if necessary; <c>null</c> if not possible right now.</summary>
    private HelperClient? Helper()
    {
        Task<Running?> starting;
        long wait;
        lock (_gate)
        {
            Adopt();
            var console = _consoleSession();
            if (_running is { } current)
            {
                if (!current.Client.IsBroken && current.SessionId == console)
                {
                    return current.Client;
                }

                AgentLog.Write(current.Client.IsBroken ? "helper connection lost" : "console session changed – restarting helper");
                _running = null;
                _ = Task.Run(current.Stop); // takes a few seconds if it hangs
            }

            if (_starting is null)
            {
                if (_disposed || console == ConsoleSessionLauncher.NoSession || TimeProvider.System.GetSteadyTime() - _lastFailure < RetryDelay)
                {
                    return null;
                }

                _starting = Task.Run(Start);
                _waitUntil = Environment.TickCount64 + (long)_startWait.TotalMilliseconds;
            }

            starting = _starting;
            wait = _waitUntil - Environment.TickCount64;
        }

        if (wait > 0)
        {
            _ = starting.Wait((int)wait);
        }

        lock (_gate)
        {
            Adopt();
            return _running?.Client;
        }
    }

    /// <summary>Takes over the helper that finished starting (caller holds the lock).</summary>
    private void Adopt()
    {
        if (_starting is not { IsCompleted: true } finished)
        {
            return;
        }

        _starting = null;
        _running = finished.Result; // never faulted, see Start
        if (_running is null)
        {
            _lastFailure = TimeProvider.System.GetSteadyTime();
        }
    }

    private Running? Start()
    {
        try
        {
            return _start();
        }
        catch (Exception ex)
        {
            AgentLog.Write($"could not start the helper: {ex.GetType().Name}: {ex.Message}");
            return null;
        }
    }

    private static Running? StartInConsole()
    {
        var id = Guid.NewGuid().ToString("N");
        var directory = AgentPaths.HelperDirectory(id);
        using var self = System.Diagnostics.Process.GetCurrentProcess();
        var config = new ElevatedSessionConfig(
            id, HelperClient.PipeNameFor(id), Environment.ProcessId, new SecurityIdentifier(WellKnownSidType.LocalSystemSid, null).Value,
            self.StartTime.ToUniversalTime().Ticks);
        config.Save(directory);

        var sas = new CancellationTokenSource();
        _ = Task.Run(() => SasServer.ServeAsync(id, static () => true, sas.Token));

        var started = ConsoleSessionLauncher.Start(AgentPaths.Executable, $"--agent-helper {id}");
        if (started is not { } helper)
        {
            AgentLog.Write("could not start the helper in the console session");
            Cleanup(directory, sas);
            return null;
        }

        var client = HelperClient.ConnectAsync(config.PipeName, AgentPaths.Executable, ConnectTimeout, CancellationToken.None).GetAwaiter().GetResult();
        if (client is null)
        {
            AgentLog.Write("could not connect to the helper");
            TryKill(helper.Process);
            helper.Process.Dispose();
            Cleanup(directory, sas);
            return null;
        }

        AgentLog.Write($"helper started in console session {helper.SessionId}");
        return new Running(client, helper.SessionId, () =>
        {
            client.Shutdown();
            client.Dispose();
            if (!helper.Process.WaitForExit(TimeSpan.FromSeconds(3)))
            {
                TryKill(helper.Process);
            }

            helper.Process.Dispose();
            Cleanup(directory, sas);
        });
    }

    private static void TryKill(Process process)
    {
        try
        {
            process.Kill();
        }
        catch (Exception ex) when (ex is InvalidOperationException or System.ComponentModel.Win32Exception)
        {
            // already gone
        }
    }

    private static void Cleanup(string directory, CancellationTokenSource sas)
    {
        sas.Cancel();
        sas.Dispose();
        try
        {
            Directory.Delete(directory, recursive: true);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            // removed with the next uninstall
        }
    }

    /// <summary>A helper process and how to stop it.</summary>
    internal sealed record Running(HelperClient Client, uint SessionId, Action Stop);
}
