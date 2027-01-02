// SPDX-License-Identifier: AGPL-3.0-only
// Copyright (C) MK-ITSolutions and contributors

using MKITS.SupportSuite.Agent.Core.Sessions;
using MKITS.SupportSuite.Common.Protocol.V0;

namespace MKITS.SupportSuite.Agent.Core.Features;

/// <summary>Mouse buttons as in <c>PointerEvent.buttons</c> (bit 0 left, 1 right, 2 middle, 3 back, 4 forward).</summary>
[Flags]
public enum PointerButtons
{
    None = 0,
    Left = 1,
    Right = 2,
    Middle = 4,
    Back = 8,
    Forward = 16,
}

/// <summary>Platform input injection (Windows: SendInput, Linux: XTest / portal, Android: accessibility).</summary>
public interface IInputInjector
{
    /// <summary>Moves the pointer to absolute virtual-desktop coordinates.</summary>
    void MovePointer(int x, int y);

    void SetButton(PointerButtons button, bool down);

    /// <summary>Wheel in notches (positive = up / right).</summary>
    void Wheel(int deltaX, int deltaY);

    /// <summary>Physical key by W3C <c>KeyboardEvent.code</c> (e.g. <c>KeyA</c>, <c>ShiftLeft</c>).</summary>
    void Key(string code, bool down);

    /// <summary>
    /// Whether the customer's system repeats a held key by itself: the X server does for XTest keys, Wayland applications
    /// do for keys from the portal. Then the repeats the viewer sends (its own keyboard's auto-repeat) are dropped, or
    /// every held key would repeat twice as fast. Windows does not repeat injected keys, so they are passed on there.
    /// </summary>
    bool RepeatsHeldKeys => false;

    /// <summary>Types text independent of the keyboard layout.</summary>
    void Text(string text);

    void Special(SpecialKeyKind kind);

    /// <summary>
    /// Whether the window that gets the next click (<paramref name="atPointer"/>: the one under the pointer) or key press (the
    /// active one) will ignore it, because it belongs to a program with more rights than the agent has. The supporter is
    /// told then – otherwise nothing explains why the mouse moves but no click works.
    /// </summary>
    bool IsRefused(bool atPointer) => false;
}

/// <summary>
/// Turns viewer input into injected input: normalized coordinates (0..65535 per monitor) → desktop pixels,
/// button masks → press/release transitions. Keys still pressed when a viewer leaves are released, so nothing
/// stays stuck on the customer's machine. The relay only accepts input from the controlling viewer, so input of one means that
/// no other has the control any more: what those still hold is released too. While the customer
/// has a question open (<see cref="CustomerQuestions"/>), input is not injected and anything pressed is released.
/// </summary>
public sealed class InputHandler(IInputInjector injector, IScreenSource screens) : ISessionChannelHandler
{
    internal const int MaxTextLength = 4096;

    private static readonly PointerButtons[] AllButtons =
        [PointerButtons.Left, PointerButtons.Right, PointerButtons.Middle, PointerButtons.Back, PointerButtons.Forward];

    private readonly object _lock = new();
    private readonly Dictionary<string, ViewerInput> _viewers = new(StringComparer.Ordinal);

    public Task HandleAsync(ISessionContext context, string viewerId, SessionPayload payload, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(context);
        ArgumentNullException.ThrowIfNull(payload);

        lock (_lock)
        {
            var state = Get(viewerId);
            var wasRefused = state.Refused;
            if (CustomerQuestions.IsOpen)
            {
                Release(state); // the customer answers, not the supporter
                return Task.CompletedTask;
            }

            foreach (var (id, other) in _viewers)
            {
                if (id != viewerId)
                {
                    Release(other); // it lost the control: its releases do not arrive any more
                }
            }

            switch (payload.BodyCase)
            {
                case SessionPayload.BodyOneofCase.PointerEvent:
                    OnPointer(state, payload.PointerEvent);
                    break;
                case SessionPayload.BodyOneofCase.KeyEvent:
                    OnKey(state, payload.KeyEvent);
                    break;
                case SessionPayload.BodyOneofCase.SpecialKey when payload.SpecialKey.Kind != SpecialKeyKind.Unspecified:
                    injector.Special(payload.SpecialKey.Kind);
                    break;
                default:
                    break;
            }

            if (state.Refused == wasRefused)
            {
                return Task.CompletedTask;
            }

            // Queued under the lock, so two changes cannot overtake each other.
            return context.SendAsync(viewerId, new SessionPayload { InputStatus = new InputStatus { Blocked = state.Refused } }, cancellationToken);
        }
    }

    /// <summary>A viewer with new keys knows of nothing yet.</summary>
    public Task OnViewerReadyAsync(ISessionContext context, string viewerId, CancellationToken cancellationToken)
    {
        lock (_lock)
        {
            if (_viewers.TryGetValue(viewerId, out var state))
            {
                state.Refused = false;
            }
        }

        return Task.CompletedTask;
    }

    public void OnViewerGone(string viewerId)
    {
        lock (_lock)
        {
            if (_viewers.Remove(viewerId, out var state))
            {
                Release(state);
            }
        }
    }

    /// <summary>Releases everything this viewer still holds pressed.</summary>
    private void Release(ViewerInput state)
    {
        foreach (var code in state.PressedKeys)
        {
            injector.Key(code, down: false);
        }

        state.PressedKeys.Clear();
        foreach (var button in AllButtons.Where(b => state.Buttons.HasFlag(b)))
        {
            injector.SetButton(button, down: false);
        }

        state.Buttons = PointerButtons.None;
    }

    private void OnPointer(ViewerInput state, PointerEvent pointer)
    {
        var buttons = (PointerButtons)(pointer.Buttons & 0x1F);
        var monitor = screens.GetMonitors().FirstOrDefault(m => m.Id == pointer.MonitorId);
        if (monitor is null)
        {
            // Unplugged, or no screen right now (UAC prompt, lock screen): no clicks without a position, but a button that
            // was let go must not stay pressed.
            SetButtons(state, state.Buttons & buttons);
            return;
        }

        var x = monitor.Left + (int)(Math.Min(pointer.X, 65535u) * (long)(monitor.Width - 1) / 65535);
        var y = monitor.Top + (int)(Math.Min(pointer.Y, 65535u) * (long)(monitor.Height - 1) / 65535);
        injector.MovePointer(x, y);
        if ((buttons & ~state.Buttons) != 0)
        {
            state.Refused = injector.IsRefused(atPointer: true);
        }

        SetButtons(state, buttons);

        if (pointer.WheelX != 0 || pointer.WheelY != 0)
        {
            injector.Wheel(Math.Clamp(pointer.WheelX, -10, 10), Math.Clamp(pointer.WheelY, -10, 10));
        }
    }

    private void SetButtons(ViewerInput state, PointerButtons buttons)
    {
        foreach (var button in AllButtons)
        {
            var isDown = buttons.HasFlag(button);
            if (state.Buttons.HasFlag(button) != isDown)
            {
                injector.SetButton(button, isDown);
            }
        }

        state.Buttons = buttons;
    }

    private void OnKey(ViewerInput state, KeyEvent key)
    {
        if (key.TextMode)
        {
            if (key.Down && !string.IsNullOrEmpty(key.Key) && key.Key.Length <= MaxTextLength)
            {
                state.Refused = injector.IsRefused(atPointer: false);
                injector.Text(key.Key);
            }

            return;
        }

        if (string.IsNullOrEmpty(key.Code) || key.Code.Length > 32)
        {
            return;
        }

        if (key.Down)
        {
            if (!state.PressedKeys.Add(key.Code) && injector.RepeatsHeldKeys)
            {
                return; // a repeat of a held key: the customer's system repeats it itself
            }
        }
        else if (!state.PressedKeys.Remove(key.Code))
        {
            return; // release without press – ignore (e.g. focus changes in the viewer)
        }

        if (key.Down)
        {
            state.Refused = injector.IsRefused(atPointer: false);
        }

        injector.Key(key.Code, key.Down);
    }

    private ViewerInput Get(string viewerId)
    {
        if (!_viewers.TryGetValue(viewerId, out var state))
        {
            state = new ViewerInput();
            _viewers[viewerId] = state;
        }

        return state;
    }

    private sealed class ViewerInput
    {
        public PointerButtons Buttons { get; set; }

        /// <summary>The last click or key went to a window that ignores it, and the viewer knows.</summary>
        public bool Refused { get; set; }

        public HashSet<string> PressedKeys { get; } = new(StringComparer.Ordinal);
    }
}
