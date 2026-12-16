// SPDX-License-Identifier: AGPL-3.0-only
// Copyright (C) MK-ITSolutions and contributors

using MKITS.SupportSuite.Agent.Windows.Platform;

namespace MKITS.SupportSuite.Agent.Windows.Tests;

public sealed class MonitorIdTests
{
    [Theory]
    [InlineData(@"\\.\DISPLAY1", 0, 1u)]
    [InlineData(@"\\.\DISPLAY3", 1, 3u)] // after DISPLAY2 was unplugged it is second in the list, but stays 3
    [InlineData(@"\\.\DISPLAY12", 0, 12u)]
    [InlineData("DISPLAY", 1, 2u)] // no number: position in the list
    [InlineData(@"\\.\DISPLAY0", 4, 5u)] // 0 is not a valid id
    public void StableId_ComesFromTheDeviceName(string deviceName, int index, uint expected) =>
        Assert.Equal(expected, DesktopScreenSource.StableId(deviceName, index));
}
