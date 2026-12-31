// SPDX-License-Identifier: AGPL-3.0-only
// Copyright (C) MK-ITSolutions and contributors

using MKITS.SupportSuite.Agent.Core.Features;

namespace MKITS.SupportSuite.Agent.Linux.Platform;

/// <summary>Screen and input of the desktop the ad-hoc client runs on: X11 directly, or Wayland through the portal.</summary>
internal interface IDesktopAccess : IAsyncDisposable
{
    IScreenSource Screen { get; }

    IInputInjector Input { get; }
}

/// <summary>A desktop that is shared until somebody stops it (Wayland).</summary>
internal interface ISharedDesktop : IDesktopAccess
{
    /// <summary>Nothing is shared any more.</summary>
    bool Stopped { get; }

    /// <summary>The desktop ended the sharing – normally because the user stopped it.</summary>
    bool StoppedByUser { get; }
}

/// <summary>Why the desktop could not be opened; <see cref="Code"/> maps to an <c>Error_*</c> text.</summary>
internal sealed class DesktopUnavailableException(string code, string message, Exception? inner = null) : Exception(message, inner)
{
    public string Code { get; } = code;
}

/// <summary>X11: capture and XTest input on the given display (owned by the caller).</summary>
internal sealed class X11DesktopAccess : IDesktopAccess
{
    /// <summary>For the input: it must not wait until a picture is captured and encoded.</summary>
    private readonly X11Display? _control;
    private readonly X11ScreenSource _screen;
    private readonly X11InputInjector _input;

    public X11DesktopAccess(X11Display display)
    {
        _control = X11Display.Open(display.Name);
        _screen = new X11ScreenSource(display, control: _control);
        _input = new X11InputInjector(_control ?? display);
    }

    public IScreenSource Screen => _screen;

    public IInputInjector Input => _input;

    public ValueTask DisposeAsync()
    {
        _input.Release();
        _screen.Dispose();
        _control?.Dispose();
        return ValueTask.CompletedTask;
    }
}
