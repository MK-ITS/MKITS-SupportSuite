// SPDX-License-Identifier: AGPL-3.0-only
// Copyright (C) MK-ITSolutions and contributors

namespace MKITS.SupportSuite.Server.Features.Devices;

/// <summary>Search and status filter of the admin device list (up to 1000 devices).</summary>
public static class DeviceListFilter
{
    /// <summary>Most devices shown at once: a page with 1000 rows, refreshed every 10 seconds, is slow (search finds the others).</summary>
    public const int MaxShown = 200;

    /// <summary>
    /// Devices with <paramref name="status"/> (any if <c>null</c>) whose name, group, system, agent version or last
    /// address contains <paramref name="text"/> (ignoring case; everything if empty), in the original order.
    /// </summary>
    public static List<DeviceSummary> Apply(IEnumerable<DeviceSummary> devices, string? text, DeviceStatus? status)
    {
        ArgumentNullException.ThrowIfNull(devices);
        var search = text?.Trim();
        return devices
            .Where(d => status is null || d.Status == status)
            .Where(d => string.IsNullOrEmpty(search) || Fields(d).Any(field => field?.Contains(search, StringComparison.OrdinalIgnoreCase) == true))
            .ToList();
    }

    private static IEnumerable<string?> Fields(DeviceSummary device) =>
        [device.Name, device.GroupName, device.Platform, device.OsName, device.OsVersion, device.AgentVersion, device.LastIp];
}
