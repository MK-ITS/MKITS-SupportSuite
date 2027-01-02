// SPDX-License-Identifier: AGPL-3.0-only
// Copyright (C) MK-ITSolutions and contributors

using Tmds.DBus.Protocol;

namespace MKITS.SupportSuite.Agent.Linux.Platform;

/// <summary>
/// Works around an error in Tmds.DBus.Protocol 0.21.3 (fixed in its repository, not in a release yet): if a message with a
/// file descriptor is read from the socket together with one before it, the descriptor is thrown away with the earlier
/// message, and the connection ends with "Received less handles than UNIX_FDS". It happens when the computer is so busy
/// that the bus sends the two before the first is read – right after connecting, the bus always announces the name.
/// </summary>
internal static class PendingMessages
{
    /// <summary>
    /// A question to the bus itself: its answer comes after everything that was sent before, so nothing is left that
    /// could be read together with the next answer. Call it before a method that returns a descriptor.
    /// </summary>
    public static Task ReceiveAllAsync(Connection connection)
    {
        MessageBuffer message;
        using (var writer = connection.GetMessageWriter())
        {
            writer.WriteMethodCallHeader("org.freedesktop.DBus", "/org/freedesktop/DBus", "org.freedesktop.DBus", "GetId");
            message = writer.CreateMessage();
        }

        return connection.CallMethodAsync(message);
    }
}
