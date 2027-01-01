// SPDX-License-Identifier: AGPL-3.0-only
// Copyright (C) MK-ITSolutions and contributors

using Microsoft.Win32.SafeHandles;
using Tmds.DBus.Protocol;

namespace MKITS.SupportSuite.Agent.Linux.Platform;

/// <summary>
/// Asks the desktop not to blank the screen and not to suspend by itself, as a video player does: the request lasts as long
/// as its D-Bus connection, so it also ends with the process. The user can still lock or suspend the computer.
/// </summary>
internal static class SleepInhibitor
{
    internal const string ApplicationName = "MKITS SupportSuite";
    internal const string Reason = "A supporter is connected";

    /// <summary>GNOME, KDE, Cinnamon, MATE.</summary>
    internal static readonly Target ScreenSaver = new(
        "org.freedesktop.ScreenSaver", "/org/freedesktop/ScreenSaver", "org.freedesktop.ScreenSaver");

    /// <summary>Xfce and other desktops with an own power manager.</summary>
    internal static readonly Target PowerManagement = new(
        "org.freedesktop.PowerManagement", "/org/freedesktop/PowerManagement/Inhibit", "org.freedesktop.PowerManagement.Inhibit");

    internal static readonly Target Login = new("org.freedesktop.login1", "/org/freedesktop/login1", "org.freedesktop.login1.Manager");

    private static readonly TimeSpan Timeout = TimeSpan.FromSeconds(10);

    /// <summary>In the user's session (for <see cref="Core.Features.KeepAwakeHandler"/>).</summary>
    public static Task<IDisposable?> HoldSessionAsync() => HoldAsync(Address.Session, [ScreenSaver, PowerManagement], AskDesktopAsync);

    /// <summary>In the system service: systemd-logind's own idle action. Nothing here needs a logged-on user.</summary>
    public static Task<IDisposable?> HoldSystemAsync() => HoldAsync(Address.System, [Login], AskLoginAsync);

    /// <summary>The first target that agrees; <c>null</c> without a bus or if none does.</summary>
    internal static async Task<IDisposable?> HoldAsync(string? address, IReadOnlyList<Target> targets, Func<Connection, Target, Task<IDisposable?>> ask)
    {
        if (address is null)
        {
            return null;
        }

        var connection = new Connection(address);
        try
        {
            await connection.ConnectAsync().AsTask().WaitAsync(Timeout).ConfigureAwait(false);
            foreach (var target in targets)
            {
                try
                {
                    return new Hold(connection, await ask(connection, target).WaitAsync(Timeout).ConfigureAwait(false));
                }
                catch (DBusException)
                {
                    // this desktop does not have it
                }
            }
        }
        catch
        {
            connection.Dispose();
            throw;
        }

        connection.Dispose();
        return null;
    }

    internal static async Task<IDisposable?> AskDesktopAsync(Connection connection, Target target)
    {
        _ = await connection.CallMethodAsync(Message(connection, target, "ss", ApplicationName, Reason), static (Message reply, object? _) => reply.GetBodyReader().ReadUInt32()).ConfigureAwait(false);
        return null; // the connection holds it
    }

    internal static async Task<IDisposable?> AskLoginAsync(Connection connection, Target target)
    {
        await PendingMessages.ReceiveAllAsync(connection).ConfigureAwait(false);
        return await connection.CallMethodAsync(Message(connection, target, "ssss", "idle", ApplicationName, Reason, "block"),
            static (Message reply, object? _) => reply.GetBodyReader().ReadHandle<SafeFileHandle>()).ConfigureAwait(false);
    }

    private static MessageBuffer Message(Connection connection, Target target, string signature, params string[] arguments)
    {
        using var writer = connection.GetMessageWriter();
        writer.WriteMethodCallHeader(target.Service, target.Path, target.Interface, "Inhibit", signature);
        foreach (var argument in arguments)
        {
            writer.WriteString(argument);
        }

        return writer.CreateMessage();
    }

    internal sealed record Target(string Service, string Path, string Interface);

    private sealed class Hold(Connection connection, IDisposable? handle) : IDisposable
    {
        public void Dispose()
        {
            handle?.Dispose();
            connection.Dispose();
        }
    }
}
