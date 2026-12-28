// SPDX-License-Identifier: AGPL-3.0-only
// Copyright (C) MK-ITSolutions and contributors

using Avalonia;
using Avalonia.Controls;
using Avalonia.Controls.ApplicationLifetimes;
using Avalonia.Themes.Fluent;
using Avalonia.Threading;
using MKITS.SupportSuite.Common.Viewer;
using MKITS.SupportSuite.Viewer.Core.Trust;
using MKITS.SupportSuite.Viewer.Desktop.Windows;

namespace MKITS.SupportSuite.Viewer.Desktop;

/// <summary>What the app shows after start: a session, or a message (no link, invalid link).</summary>
internal sealed record StartMode(ViewerLaunchLink? Link, string Message)
{
    public static StartMode Info(string? registrationError) =>
        new(null, registrationError is null ? Ui.Get("Info_Text") : Ui.Format("Info_RegistrationFailed", registrationError));

    public static StartMode InvalidLink() => new(null, Ui.Get("Info_InvalidLink"));

    public static StartMode Session(ViewerLaunchLink link) => new(link, string.Empty);
}

/// <summary>Avalonia application (code only, no XAML). Ends when the last window is closed.</summary>
internal sealed class App(StartMode mode) : Application
{
    public override void Initialize() => Styles.Add(new FluentTheme());

    public override void OnFrameworkInitializationCompleted()
    {
        if (ApplicationLifetime is IClassicDesktopStyleApplicationLifetime desktop)
        {
            // Last resort for an exception no handler caught: it ended the viewer – and the supporter's session view.
            // Logged (where there is a console) and survived; several such exceptions have been fixed in the clients.
            Dispatcher.UIThread.UnhandledException += (_, e) =>
            {
                e.Handled = true; // first: a handler that throws itself would let the original exception through
                try
                {
                    Console.Error.WriteLine($"unexpected error: {e.Exception}");
                }
                catch (Exception)
                {
                    // Nothing more can be done here; the viewer goes on.
                }
            };

            desktop.ShutdownMode = ShutdownMode.OnLastWindowClose;
            desktop.MainWindow = CreateMainWindow();
        }

        base.OnFrameworkInitializationCompleted();
    }

    public static int Run(StartMode mode, string[] args) =>
        AppBuilder.Configure(() => new App(mode))
            .UsePlatformDetect()
            .StartWithClassicDesktopLifetime(args);

    private Window CreateMainWindow()
    {
        if (mode.Link is not { } link)
        {
            return new MessageWindow(Ui.Get("App_Title"), mode.Message, Ui.Get("Ok"), no: null);
        }

        // Trust on first use (ADR-0032): a link can come from anywhere, so a new server needs the user's yes.
        var trusted = new TrustedServerStore(TrustedServerStore.DefaultPath);
        if (trusted.IsTrusted(link.Server))
        {
            return new SessionWindow(link);
        }

        return new MessageWindow(
            Ui.Get("Trust_Title"), Ui.Format("Trust_Text", link.ServerDisplayName), Ui.Get("Trust_Connect"), Ui.Get("Cancel"),
            answered: yes =>
            {
                if (yes)
                {
                    trusted.Trust(link.Server);
                    new SessionWindow(link).Show(); // shown before the question closes, so the app keeps running
                }
            });
    }
}
