// SPDX-License-Identifier: AGPL-3.0-only
// Copyright (C) MK-ITSolutions and contributors

using Avalonia;
using Avalonia.Controls;
using Avalonia.Layout;
using Avalonia.Media;

namespace MKITS.SupportSuite.Viewer.Desktop.Windows;

/// <summary>
/// A small message or question. <c>answered</c> runs once, before the window closes: <c>true</c> for the first button,
/// <c>false</c> for the second one or when the window is closed otherwise (the safe default).
/// </summary>
internal sealed class MessageWindow : Window
{
    private Action<bool>? _answered;

    public MessageWindow(string title, string text, string yes, string? no, Action<bool>? answered = null)
    {
        _answered = answered;
        Title = title;
        CanResize = false;
        SizeToContent = SizeToContent.WidthAndHeight;
        WindowStartupLocation = WindowStartupLocation.CenterScreen;

        var buttons = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 8, HorizontalAlignment = HorizontalAlignment.Right };
        var yesButton = new Button { Content = yes, IsDefault = no is null };
        yesButton.Click += (_, _) => Answer(true);
        buttons.Children.Add(yesButton);
        if (no is not null)
        {
            var noButton = new Button { Content = no, IsCancel = true, IsDefault = true };
            noButton.Click += (_, _) => Answer(false);
            buttons.Children.Add(noButton);
        }

        Content = new StackPanel
        {
            Margin = new Thickness(20),
            Spacing = 16,
            MaxWidth = 480,
            Children =
            {
                new TextBlock { Text = title, FontWeight = FontWeight.Bold, FontSize = 16 },
                new TextBlock { Text = text, TextWrapping = TextWrapping.Wrap },
                buttons,
            },
        };

        Closing += (_, _) => Interlocked.Exchange(ref _answered, null)?.Invoke(false);
    }

    private void Answer(bool yes)
    {
        Interlocked.Exchange(ref _answered, null)?.Invoke(yes);
        Close();
    }
}
