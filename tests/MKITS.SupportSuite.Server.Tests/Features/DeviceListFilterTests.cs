// SPDX-License-Identifier: AGPL-3.0-only
// Copyright (C) MK-ITSolutions and contributors

using MKITS.SupportSuite.Server.Features.Devices;

namespace MKITS.SupportSuite.Server.Tests.Features;

public sealed class DeviceListFilterTests
{
    private static readonly DeviceSummary[] Devices =
    [
        Device("FRONTDESK-01", "Office", "windows", "Windows 11", DeviceStatus.Active, "203.0.113.10"),
        Device("build-server", "Servers", "linux", "Ubuntu 24.04", DeviceStatus.PendingApproval, "198.51.100.7"),
        Device("Old laptop", "Office", "windows", "Windows 10", DeviceStatus.Disabled, null),
    ];

    [Theory]
    [InlineData(null, null, 3)]
    [InlineData("  ", null, 3)]
    [InlineData("frontdesk", null, 1)] // name, ignoring case
    [InlineData("office", null, 2)] // group
    [InlineData("ubuntu", null, 1)] // system
    [InlineData("198.51.100", null, 1)] // last address
    [InlineData(null, DeviceStatus.PendingApproval, 1)]
    [InlineData("office", DeviceStatus.Disabled, 1)]
    [InlineData("nothing like this", null, 0)]
    public void Apply_SearchesTheVisibleFields_AndFiltersByStatus(string? text, DeviceStatus? status, int expected) =>
        Assert.Equal(expected, DeviceListFilter.Apply(Devices, text, status).Count);

    private static readonly string[] WindowsDevicesInOrder = ["FRONTDESK-01", "Old laptop"];

    [Fact]
    public void Apply_KeepsTheOrder() =>
        Assert.Equal(WindowsDevicesInOrder, DeviceListFilter.Apply(Devices, "windows", null).Select(d => d.Name));

    private static DeviceSummary Device(string name, string group, string platform, string os, DeviceStatus status, string? ip) =>
        new(Guid.NewGuid(), name, Guid.NewGuid(), group, platform, os, null, "0.1.0", status, DateTimeOffset.UnixEpoch, null, ip, DevicePermissions.None);
}
