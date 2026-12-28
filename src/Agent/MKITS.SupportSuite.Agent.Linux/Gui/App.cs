// SPDX-License-Identifier: AGPL-3.0-only
// Copyright (C) MK-ITSolutions and contributors

using Avalonia;
using Avalonia.Controls;
using Avalonia.Controls.ApplicationLifetimes;
using Avalonia.Themes.Fluent;
using Avalonia.Threading;

namespace MKITS.SupportSuite.Agent.Linux.Gui;

/// <summary>Avalonia application (code only, no XAML). What it shows first comes from the start callback.</summary>
internal sealed class App(Action<IClassicDesktopStyleApplicationLifetime> start) : Application
{
    public override void Initialize() => Styles.Add(new FluentTheme());

    public override void OnFrameworkInitializationCompleted()
    {
        if (ApplicationLifetime is IClassicDesktopStyleApplicationLifetime desktop)
        {
            // Last resort for an exception no handler caught (a button, a timer, an async continuation): it ended the
            // program – mid-session. It is logged (terminal or journal), the customer is told in the session window, and
            // the program goes on. Several such exceptions have been fixed; this keeps the next one from being a crash.
            Dispatcher.UIThread.UnhandledException += (_, e) =>
            {
                e.Handled = true; // first: a handler that throws itself would let the original exception through
                try
                {
                    Console.Error.WriteLine($"unexpected error: {e.Exception}");
                    foreach (var window in desktop.Windows.OfType<SessionWindow>())
                    {
                        window.ShowMessage(Ui.Get("App_Title"), Ui.Format("Error_Unexpected", e.Exception.Message), DateTimeOffset.Now);
                    }
                }
                catch (Exception)
                {
                    // Nothing more can be done here; the program goes on.
                }
            };

            start(desktop);
        }

        base.OnFrameworkInitializationCompleted();
    }

    /// <summary>Runs the UI until the last window is closed.</summary>
    public static int Run(Func<Window> createMainWindow, string[] args) => Run(desktop =>
    {
        desktop.ShutdownMode = ShutdownMode.OnLastWindowClose;
        desktop.MainWindow = createMainWindow();
    }, args);

    /// <summary>
    /// Installed agent: the session window of the service's session, possibly hidden ("silent" policy); the UI runs
    /// until the service ends the session.
    /// </summary>
    public static int RunBridged(Stream stream, string[] args) => Run(desktop =>
    {
        desktop.ShutdownMode = ShutdownMode.OnExplicitShutdown;
        _ = SessionWindow.StartBridged(stream, () => desktop.Shutdown());
    }, args);

    private static int Run(Action<IClassicDesktopStyleApplicationLifetime> start, string[] args) =>
        AppBuilder.Configure(() => new App(start))
            .UsePlatformDetect()
            .StartWithClassicDesktopLifetime(args);
}
