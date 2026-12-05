// SPDX-License-Identifier: AGPL-3.0-only
// Copyright (C) MK-ITSolutions and contributors

using MKITS.SupportSuite.Common.Viewer;
using MKITS.SupportSuite.Viewer.Desktop.Platform;

namespace MKITS.SupportSuite.Viewer.Desktop;

/// <summary>
/// Entry point. <c>mkits-viewer &lt;link&gt;</c> opens a session from a <c>mkits-viewer://</c> link (what the browser
/// runs); without arguments the app explains how sessions are opened. Every start (re)registers the link handler for
/// the current user, so a moved or updated executable keeps working; <c>--register</c> only does that.
/// </summary>
internal static class Program
{
    [STAThread]
    public static int Main(string[] args)
    {
        var registrationError = LinkHandler.Register();
        if (args is ["--register"])
        {
            return registrationError is null ? 0 : 1;
        }

        if (args.Length == 0)
        {
            return App.Run(StartMode.Info(registrationError), args);
        }

        return ViewerLaunchLink.TryParse(args[0], out var link)
            ? App.Run(StartMode.Session(link), args)
            : App.Run(StartMode.InvalidLink(), args);
    }
}
