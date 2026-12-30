// SPDX-License-Identifier: AGPL-3.0-only
// Copyright (C) MK-ITSolutions and contributors

namespace MKITS.SupportSuite.Agent.Windows.UI;

/// <summary>
/// A question to the end user with a "yes" and a "no" button; "no" is the default, and closing the window means "no".
/// Unlike a message box, the program can close it when the answer does not matter any more.
/// </summary>
internal class QuestionForm : Form
{
    public QuestionForm(string title, string question, string yes, string no, string? note = null)
    {
        Text = title;
        FormBorderStyle = FormBorderStyle.FixedDialog;
        StartPosition = FormStartPosition.CenterScreen;
        MaximizeBox = false;
        MinimizeBox = false;
        TopMost = true;
        AutoSize = true;
        AutoSizeMode = AutoSizeMode.GrowAndShrink;
        Padding = new Padding(16);

        var text = new Label
        {
            AutoSize = true,
            MaximumSize = new Size(460, 0),
            Text = question,
            UseMnemonic = false, // names of people and files may contain "&"
            UseCompatibleTextRendering = true, // also breaks a long file name, so its ending (.exe) is never cut off
            Margin = new Padding(0, 0, 0, 16),
        };

        var allow = new Button { Text = yes, DialogResult = DialogResult.Yes, AutoSize = true };
        var deny = new Button { Text = no, DialogResult = DialogResult.No, AutoSize = true };
        var buttons = new FlowLayoutPanel { FlowDirection = FlowDirection.RightToLeft, Dock = DockStyle.Fill, AutoSize = true };
        buttons.Controls.Add(deny);
        buttons.Controls.Add(allow);

        var layout = new TableLayoutPanel { ColumnCount = 1, AutoSize = true, Dock = DockStyle.Fill };
        layout.Controls.Add(text);
        if (note is not null)
        {
            layout.Controls.Add(new Label
            {
                AutoSize = true,
                MaximumSize = new Size(460, 0),
                Text = note,
                Font = new Font(SystemFonts.MessageBoxFont ?? DefaultFont, FontStyle.Bold),
                Margin = new Padding(0, 0, 0, 16),
            });
        }

        layout.Controls.Add(buttons);
        Controls.Add(layout);

        // "No" is the default: pressing Enter by accident must not grant anything.
        AcceptButton = deny;
        CancelButton = deny;
    }

    /// <summary>
    /// Shows the question on the window's thread. The answer always comes: "no" if <paramref name="cancellationToken"/> is
    /// canceled (the viewer left; the question closes itself) or if the window is gone. A question that never returned
    /// kept every supporter's input paused, because the customer seemed to be deciding.
    /// </summary>
    /// <param name="onUi">Runs an action on the window's thread; <c>false</c> if that is not possible any more.</param>
    /// <param name="create">Creates the question.</param>
    /// <param name="owner">The window it belongs to, or <c>null</c> (the window may be hidden).</param>
    /// <param name="cancellationToken">The answer does not matter any more.</param>
    public static async Task<bool> AskAsync(Func<Action, bool> onUi, Func<QuestionForm> create, IWin32Window? owner, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(onUi);
        ArgumentNullException.ThrowIfNull(create);

        var result = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);

        // Whatever happens to the window: canceled means answered. Closing the question below is only tidying up.
        using var canceled = cancellationToken.Register(() => result.TrySetResult(false));
        var asked = onUi(() =>
        {
            try
            {
                if (cancellationToken.IsCancellationRequested)
                {
                    result.TrySetResult(false);
                    return;
                }

                using var question = create();

                // Through the window, which has a handle; the question's own exists only once it is shown.
                using var registration = cancellationToken.Register(() => onUi(() =>
                {
                    if (!question.IsDisposed)
                    {
                        question.Close();
                    }
                }));
                result.TrySetResult(question.ShowDialog(owner) == DialogResult.Yes);
            }
            catch (Exception ex)
            {
                result.TrySetException(ex); // the caller declines
            }
        });
        if (!asked)
        {
            result.TrySetResult(false);
        }

        return await result.Task.ConfigureAwait(false);
    }
}
