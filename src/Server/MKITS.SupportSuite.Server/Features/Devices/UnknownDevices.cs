// SPDX-License-Identifier: AGPL-3.0-only
// Copyright (C) MK-ITSolutions and contributors

using System.Net;
using MKITS.SupportSuite.Common.Timing;
using MKITS.SupportSuite.Server.Features.IpBans;
using MKITS.SupportSuite.Server.Infrastructure.Localization;

namespace MKITS.SupportSuite.Server.Features.Devices;

/// <summary>An installed agent the server does not know. Nothing here is verified: the computer says so itself.</summary>
/// <param name="DeviceId">The id it got when it was enrolled.</param>
/// <param name="Name">Name of the computer; <c>null</c> from agents before protocol 0.12.</param>
/// <param name="Platform">windows, linux or android.</param>
/// <param name="AgentVersion">Version of the agent.</param>
/// <param name="Address">Where it connects from.</param>
public sealed record UnknownDevice(Guid DeviceId, string? Name, string? Platform, string? AgentVersion, string? Address);

/// <summary>
/// Installed agents that were refused because their device does not exist here: removed while the agent stayed installed,
/// or enrolled after the backup that was restored. They try again every five minutes for ever, and without this list
/// nobody would learn which computers are missing after a restore. In memory, bounded, for the Admins' device page.
/// </summary>
public sealed class UnknownDevices(TimeProvider timeProvider)
{
    internal const int Capacity = 1000;

    /// <summary>An agent that has not tried for this long is switched off, enrolled again or uninstalled.</summary>
    internal static readonly TimeSpan Retention = TimeSpan.FromHours(1);

    private readonly Dictionary<Guid, (UnknownDevice Device, DateTimeOffset At)> _devices = [];
    private readonly Lock _gate = new();

    public void Add(UnknownDevice device)
    {
        ArgumentNullException.ThrowIfNull(device);
        var now = timeProvider.GetSteadyTime();
        lock (_gate)
        {
            if (!_devices.ContainsKey(device.DeviceId) && _devices.Count >= Capacity)
            {
                RemoveExpired(now);
                if (_devices.Count >= Capacity)
                {
                    _devices.Remove(_devices.MinBy(d => d.Value.At).Key);
                }
            }

            _devices[device.DeviceId] = (device, now);
        }
    }

    /// <summary>Those that tried within <see cref="Retention"/>, by name.</summary>
    public IReadOnlyList<UnknownDevice> List()
    {
        lock (_gate)
        {
            RemoveExpired(timeProvider.GetSteadyTime());
            return [.. _devices.Values.Select(d => d.Device).OrderBy(d => d.Name ?? string.Empty, NameOrder.Comparer).ThenBy(d => d.Address, StringComparer.Ordinal)];
        }
    }

    internal static string? AddressText(IPAddress? address) => address is null ? null : IpNetworks.Normalize(address).ToString();

    private void RemoveExpired(DateTimeOffset now)
    {
        foreach (var id in _devices.Where(d => now - d.Value.At > Retention).Select(d => d.Key).ToList())
        {
            _devices.Remove(id);
        }
    }
}
