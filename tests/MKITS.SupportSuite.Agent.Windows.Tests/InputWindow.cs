// SPDX-License-Identifier: AGPL-3.0-only
// Copyright (C) MK-ITSolutions and contributors

using System.Threading.Channels;
using MKITS.SupportSuite.Agent.Core.Features;
using MKITS.SupportSuite.Agent.Windows.Platform;

namespace MKITS.SupportSuite.Agent.Windows.Tests;

/// <summary>A real window with a text box that has the focus and the pointer above it; tells what arrives there.</summary>
internal sealed class InputWindow : IAsyncDisposable
{
    private static readonly TimeSpan Limit = TimeSpan.FromSeconds(20);

    private readonly Channel<Keys> _keys = Channel.CreateUnbounded<Keys>();
    private readonly Channel<MouseButtons> _clicks = Channel.CreateUnbounded<MouseButtons>();
    private readonly Form _form;
    private readonly TextBox _text;
    private readonly Thread _thread;

    private InputWindow(TaskCompletionSource shown)
    {
        var ready = new ManualResetEventSlim();
        Form? form = null;
        TextBox? text = null;
        _thread = new Thread(() =>
        {
            text = new TextBox { Multiline = true, Dock = DockStyle.Fill, ShortcutsEnabled = false };
            form = new Form { TopMost = true, StartPosition = FormStartPosition.Manual, Location = new Point(40, 40), Size = new Size(400, 300) };
            form.Controls.Add(text);
            text.KeyDown += (_, e) => _keys.Writer.TryWrite(e.KeyCode);
            text.MouseDown += (_, e) => _clicks.Writer.TryWrite(e.Button);
            form.Shown += (_, _) =>
            {
                form.Activate();
                text.Focus();
                shown.TrySetResult();
            };
            _ = form.Handle;
            ready.Set();
            Application.Run(form);
        });
        _thread.SetApartmentState(ApartmentState.STA);
        _thread.IsBackground = true;
        _thread.Start();
        ready.Wait();
        ready.Dispose();
        _form = form!;
        _text = text!;
    }

    public static async Task<InputWindow> OpenAsync()
    {
        var shown = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var window = new InputWindow(shown);
        await shown.Task.WaitAsync(Limit);

        // A click makes it the active window, whatever had the focus before.
        var center = window._form.Invoke(() => window._text.PointToScreen(new Point(window._text.Width / 2, window._text.Height / 2)));
        var injector = new SendInputInjector();
        for (var attempt = 0; attempt < 10; attempt++)
        {
            window._form.Invoke(() =>
            {
                window._form.BringToFront();
                window._form.Activate();
            });
            injector.MovePointer(center.X, center.Y);
            injector.SetButton(PointerButtons.Left, down: true);
            injector.SetButton(PointerButtons.Left, down: false);
            await Task.Delay(300 * (attempt + 1)); // something of the machine itself may cover it for a moment
            if (window._clicks.Reader.TryRead(out _))
            {
                while (window._clicks.Reader.TryRead(out _))
                {
                    // late ones of earlier attempts
                }

                return window;
            }
        }

        await window.DisposeAsync();
        throw new InvalidOperationException("The window gets no input on this machine.");
    }

    public async Task<Keys> WaitForKeyAsync() => await _keys.Reader.ReadAsync().AsTask().WaitAsync(Limit);

    public async Task<MouseButtons> WaitForClickAsync() => await _clicks.Reader.ReadAsync().AsTask().WaitAsync(Limit);

    /// <summary>The text (line breaks as <c>\n</c>) once it has the expected length or no longer grows.</summary>
    public async Task<string> WaitForTextAsync(int length)
    {
        var text = string.Empty;
        for (var unchanged = 0; unchanged < 30 && text.Length < length; unchanged++)
        {
            await Task.Delay(100);
            var now = _form.Invoke(() => _text.Text).ReplaceLineEndings("\n");
            if (now.Length != text.Length)
            {
                unchanged = 0;
            }

            text = now;
        }

        return text;
    }

    public ValueTask DisposeAsync()
    {
        _form.Invoke(_form.Close);
        _thread.Join(Limit);
        return ValueTask.CompletedTask;
    }
}
