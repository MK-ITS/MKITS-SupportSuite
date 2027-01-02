// SPDX-License-Identifier: AGPL-3.0-only
// Copyright (C) MK-ITSolutions and contributors

using MKITS.SupportSuite.Agent.Core.Features;
using MKITS.SupportSuite.Agent.Linux.Platform;
using MKITS.SupportSuite.Common.Protocol.V0;
using MKITS.SupportSuite.Common.Timing;

namespace MKITS.SupportSuite.Agent.Linux.Permanent;

/// <summary>
/// Screen and input of whoever is logged on graphically right now – or of the login screen, if it runs on X11 – for
/// the system service. Follows logins, logouts and user switches: the desktop is looked up again every few seconds
/// and whenever the X connection broke. Without a desktop (Wayland login screen, headless server) there are no
/// monitors and input is dropped.
/// </summary>
internal sealed class SessionDesktop(
    Func<LoginSession?> findSession,
    Func<LoginSession, (UserDesktop? Desktop, DesktopProblem Problem)> resolve,
    TimeProvider? timeProvider = null)
    : IScreenSource, IInputInjector, IDisposable
{
    private static readonly TimeSpan RecheckInterval = TimeSpan.FromSeconds(5);

    /// <summary>The same while there is no desktop: somebody may log on any moment.</summary>
    private static readonly TimeSpan MissingInterval = TimeSpan.FromSeconds(2);

    private readonly TimeProvider _time = timeProvider ?? TimeProvider.System;
    private readonly Lock _gate = new();
    private Connected? _current;
    private Task<LoginSession?>? _checking;
    private DateTimeOffset _nextCheck = DateTimeOffset.MinValue;
    private DesktopProblem _lastProblem = DesktopProblem.None;
    private bool _disposed;

    public SessionDesktop()
        : this(DesktopLocator.FindScreenSession, DesktopLocator.Resolve)
    {
    }

    public IReadOnlyList<MonitorDescriptor> GetMonitors() => WithInput(c => c.Screen.GetMonitors(), []);

    public EncodedFrame? Capture(uint monitorId, int quality, CancellationToken cancellationToken) =>
        WithScreen(c => c.Screen.Capture(monitorId, quality, cancellationToken), null);

    /// <summary>Known without a desktop: the viewer negotiates the codec before anybody may be logged on.</summary>
    public IReadOnlyCollection<VideoCodec> StreamCodecs => H264Streams.Codecs;

    /// <summary>After a login or user switch the new desktop's source has no encoder for the stream: it starts with a keyframe.</summary>
    public EncodedFrame? CaptureStream(uint monitorId, string streamKey, VideoCodec codec, int quality, bool keyframe, CancellationToken cancellationToken) =>
        WithScreen(c => c.Screen.CaptureStream(monitorId, streamKey, codec, quality, keyframe, cancellationToken), null);

    public void ReleaseStream(string streamKey) => WithScreen<object?>(c =>
    {
        c.Screen.ReleaseStream(streamKey);
        return null;
    }, null);

    public void MovePointer(int x, int y) => WithInput(c => c.Input.MovePointer(x, y));

    public void SetButton(PointerButtons button, bool down) => WithInput(c => c.Input.SetButton(button, down));

    public void Wheel(int deltaX, int deltaY) => WithInput(c => c.Input.Wheel(deltaX, deltaY));

    /// <summary>The X server auto-repeats a key held with XTest.</summary>
    public bool RepeatsHeldKeys => true;

    public void Key(string code, bool down) => WithInput(c => c.Input.Key(code, down));

    public void Text(string text) => WithInput(c => c.Input.Text(text));

    public void Special(SpecialKeyKind kind) => WithInput(c => c.Input.Special(kind));

    public void Dispose()
    {
        lock (_gate)
        {
            _disposed = true;
            _current?.Dispose();
            _current = null;
        }
    }

    private void WithInput(Action<Connected> action) => WithInput<object?>(c =>
    {
        action(c);
        return null;
    }, null);

    /// <summary>Input and the list of monitors, on their own connection: they never wait for a picture.</summary>
    private T WithInput<T>(Func<Connected, T> action, T fallback) => With(static c => c.InputGate, action, fallback);

    private T WithScreen<T>(Func<Connected, T> action, T fallback) => With(static c => c.ScreenGate, action, fallback);

    private T With<T>(Func<Connected, Lock> gate, Func<Connected, T> action, T fallback)
    {
        Connected connected;
        lock (_gate)
        {
            if (_disposed || Current() is not { } current)
            {
                return fallback;
            }

            connected = current;
        }

        lock (gate(connected))
        {
            return connected.Disposed ? fallback : action(connected); // replaced meanwhile: the next call gets the new one
        }
    }

    private Connected? Current()
    {
        var now = _time.GetSteadyTime();
        LoginSession? session;
        if (_current is { IsBroken: false } current)
        {
            if (_checking is null)
            {
                if (now < _nextCheck)
                {
                    return current;
                }

                _checking = Task.Run(findSession); // may take seconds on a busy computer: the picture goes on meanwhile
            }

            if (!_checking.IsCompleted)
            {
                return current;
            }

            var check = _checking;
            _checking = null;
            _nextCheck = now + RecheckInterval;
            if (!check.IsCompletedSuccessfully || check.Result?.Id == current.SessionId)
            {
                return current;
            }

            AgentLog.Write("the graphical session changed");
            session = check.Result;
            current.Dispose();
            _current = null;
        }
        else
        {
            if (_current is { } lost)
            {
                AgentLog.Write("X connection lost");
                lost.Dispose();
                _current = null;
                _checking = null;
            }
            else if (now < _nextCheck)
            {
                return null; // every picture and every mouse movement asks
            }

            session = findSession();
        }

        _nextCheck = now + MissingInterval;
        var (desktop, problem) = session is null ? (null, DesktopProblem.NobodyLoggedOn) : resolve(session);
        if (desktop is null)
        {
            Report(problem, problem switch
            {
                DesktopProblem.Wayland => "the logged-on user runs a Wayland session – screen and input go through the session window (portal)",
                DesktopProblem.NoDisplay => "graphical session without a usable X display",
                _ => "nobody is logged on graphically – screen and input are not available",
            });
            return null;
        }

        var display = X11Display.OpenSurvivable(desktop.Display, desktop.Cookie);
        var control = display is null ? null : X11Display.OpenSurvivable(desktop.Display, desktop.Cookie);
        if (display is null || control is null)
        {
            display?.Dispose();
            Report(DesktopProblem.NoDisplay, $"cannot open X display {desktop.Display} of {desktop.User.Name}"
                + (desktop.Cookie is null ? " (no X authority cookie found)" : string.Empty));
            return null;
        }

        AgentLog.Write($"connected to X display {desktop.Display} of {desktop.User.Name} (session {desktop.Session.Id})");
        _lastProblem = DesktopProblem.None;
        _current = new Connected(desktop.Session.Id, display, control);
        _nextCheck = now + RecheckInterval;
        return _current;
    }

    /// <summary>Logs a problem once, not every few seconds.</summary>
    private void Report(DesktopProblem problem, string message)
    {
        if (problem != _lastProblem)
        {
            AgentLog.Write(message);
            _lastProblem = problem;
        }
    }

    /// <param name="sessionId">The graphical session.</param>
    /// <param name="display">For capturing.</param>
    /// <param name="control">For the input and the list of monitors.</param>
    private sealed class Connected(string sessionId, X11Display display, X11Display control) : IDisposable
    {
        public string SessionId { get; } = sessionId;

        public Lock ScreenGate { get; } = new();

        public Lock InputGate { get; } = new();

        public bool Disposed { get; private set; }

        public bool IsBroken => display.IsBroken || control.IsBroken;

        public X11ScreenSource Screen { get; } = new(display, control: control);

        public X11InputInjector Input { get; } = new(control);

        public void Dispose()
        {
            lock (ScreenGate)
            {
                lock (InputGate)
                {
                    Disposed = true;
                    Input.Release(); // a user switch: the other user's desktop stays, with every key that is still held
                    Screen.Dispose();
                    control.Dispose();
                    display.Dispose();
                }
            }
        }
    }
}
