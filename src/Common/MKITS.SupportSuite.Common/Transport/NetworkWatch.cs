// SPDX-License-Identifier: AGPL-3.0-only
// Copyright (C) MK-ITSolutions and contributors

using System.Net.NetworkInformation;

namespace MKITS.SupportSuite.Common.Transport;

/// <summary>
/// Calls back when the computer's network addresses change (Windows: the system's notification, Linux: netlink): a
/// connection made before is often dead now (<see cref="FrameSocket.CheckNow"/>), and one that waits for its next attempt
/// can try at once. Where the notification is not available, nothing is watched: timeouts and delays apply as before.
/// </summary>
public static class NetworkWatch
{
    public static IDisposable Subscribe(Action changed)
    {
        ArgumentNullException.ThrowIfNull(changed);
        NetworkAddressChangedEventHandler handler = (_, _) => changed();
        try
        {
            NetworkChange.NetworkAddressChanged += handler;
        }
        catch (Exception ex) when (ex is NetworkInformationException or PlatformNotSupportedException or System.Net.Sockets.SocketException)
        {
            return new Subscription(null);
        }

        return new Subscription(handler);
    }

    private sealed class Subscription(NetworkAddressChangedEventHandler? handler) : IDisposable
    {
        private NetworkAddressChangedEventHandler? _handler = handler;

        public void Dispose()
        {
            if (Interlocked.Exchange(ref _handler, null) is { } handler)
            {
                NetworkChange.NetworkAddressChanged -= handler;
            }
        }
    }
}
