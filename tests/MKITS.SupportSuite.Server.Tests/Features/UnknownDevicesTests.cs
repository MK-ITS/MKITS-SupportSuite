// SPDX-License-Identifier: AGPL-3.0-only
// Copyright (C) MK-ITSolutions and contributors

using MKITS.SupportSuite.Server.Features.Devices;
using MKITS.SupportSuite.Server.Tests.TestSupport;

namespace MKITS.SupportSuite.Server.Tests.Features;

public sealed class UnknownDevicesTests
{
    private readonly ManualTimeProvider _time = new();
    private readonly UnknownDevices _devices;

    public UnknownDevicesTests() => _devices = new UnknownDevices(_time);

    [Fact]
    public void List_ShowsEachOnce_ByName_AndForgetsThoseThatStopTrying()
    {
        var first = Add("PC-10");
        Add("PC-2");
        _devices.Add(new UnknownDevice(first, "PC-10", "windows", "0.1.0", "203.0.113.9")); // the next attempt

        Assert.Equal(["PC-2", "PC-10"], _devices.List().Select(d => d.Name));
        Assert.Equal("203.0.113.9", _devices.List()[1].Address);

        _time.Advance(UnknownDevices.Retention);
        Add("PC-10");
        _time.Advance(TimeSpan.FromMinutes(1));
        Assert.Single(_devices.List());
    }

    [Fact]
    public void Add_IsBounded_TheOldestGoes()
    {
        Add("oldest");
        for (var i = 0; i < UnknownDevices.Capacity; i++)
        {
            _time.Advance(TimeSpan.FromMilliseconds(1));
            Add("PC");
        }

        Assert.Equal(UnknownDevices.Capacity, _devices.List().Count);
        Assert.DoesNotContain(_devices.List(), d => d.Name == "oldest");
    }

    private Guid Add(string name)
    {
        var id = Guid.NewGuid();
        _devices.Add(new UnknownDevice(id, name, "windows", "0.1.0", "203.0.113.8"));
        return id;
    }
}
