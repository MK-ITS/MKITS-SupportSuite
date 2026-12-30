// SPDX-License-Identifier: AGPL-3.0-only
// Copyright (C) MK-ITSolutions and contributors

using System.Diagnostics.CodeAnalysis;
using System.Globalization;
using System.Net;
using System.Net.Sockets;

namespace MKITS.SupportSuite.Server.Features.IpBans;

/// <summary>
/// Helpers for normalizing client addresses and turning them into the network that is counted and banned.
/// </summary>
public static class IpNetworks
{
    /// <summary>IPv4 addresses mapped into IPv6 (<c>::ffff:1.2.3.4</c>) are treated as plain IPv4.</summary>
    public static IPAddress Normalize(IPAddress address)
    {
        ArgumentNullException.ThrowIfNull(address);
        return address.IsIPv4MappedToIPv6 ? address.MapToIPv4() : address;
    }

    /// <summary>
    /// The network a client is counted and banned by: <c>/32</c> for IPv4, <c>/<paramref name="ipv6PrefixLength"/></c> for IPv6.
    /// </summary>
    public static System.Net.IPNetwork ClientNetwork(IPAddress address, int ipv6PrefixLength)
    {
        var normalized = Normalize(address);
        return normalized.AddressFamily == AddressFamily.InterNetwork
            ? new System.Net.IPNetwork(normalized, 32)
            : new System.Net.IPNetwork(Mask(normalized, ipv6PrefixLength), ipv6PrefixLength);
    }

    /// <summary>
    /// Parses CIDR notation; a plain address is accepted as a single-host network. An address inside the network
    /// (<c>192.0.2.7/24</c>) stands for the network (<c>192.0.2.0/24</c>).
    /// </summary>
    public static bool TryParseNetwork(string value, out System.Net.IPNetwork network)
    {
        network = default;
        var slash = value.IndexOf('/', StringComparison.Ordinal);
        if (!TryParseAddress(slash < 0 ? value : value[..slash], out var address))
        {
            return false;
        }

        var bits = address.GetAddressBytes().Length * 8;
        var prefix = bits;
        if (slash >= 0 && (!int.TryParse(value.AsSpan(slash + 1), NumberStyles.None, CultureInfo.InvariantCulture, out prefix) || prefix > bits))
        {
            return false;
        }

        if (address.IsIPv4MappedToIPv6)
        {
            if (prefix < 96)
            {
                return false; // clients are compared as IPv4 addresses: this network would never match one
            }

            address = address.MapToIPv4();
            prefix -= 96;
        }

        network = new System.Net.IPNetwork(Mask(address, prefix), prefix);
        return true;
    }

    /// <summary>
    /// A complete address. <see cref="IPAddress.TryParse(string, out IPAddress)"/> also accepts <c>10</c> (0.0.0.10),
    /// <c>192.168.1</c> (192.168.0.1) and octal parts (<c>010.0.0.1</c> is 8.0.0.1) – as a ban or an allow-list entry that
    /// would silently mean another computer.
    /// </summary>
    public static bool TryParseAddress(string value, [NotNullWhen(true)] out IPAddress? address) =>
        IPAddress.TryParse(value, out address)
        && (address.AddressFamily == AddressFamily.InterNetwork
            ? string.Equals(address.ToString(), value, StringComparison.Ordinal)
            : address.ScopeId == 0 && !value.Contains('[', StringComparison.Ordinal));

    /// <summary>Clears all bits after <paramref name="prefixLength"/>.</summary>
    internal static IPAddress Mask(IPAddress address, int prefixLength)
    {
        var bytes = address.GetAddressBytes();
        for (var bit = prefixLength; bit < bytes.Length * 8; bit++)
        {
            bytes[bit / 8] &= (byte)~(0x80 >> (bit % 8));
        }

        return new IPAddress(bytes);
    }
}
