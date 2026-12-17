// SPDX-License-Identifier: AGPL-3.0-only
// Copyright (C) MK-ITSolutions and contributors

using MKITS.SupportSuite.Viewer.Core.Input;

namespace MKITS.SupportSuite.Viewer.Core.Tests;

public sealed class HeldInputTests
{
    [Fact]
    public void Release_KeysAndButtonStillPressed_ReturnsThemOnce()
    {
        var held = new HeldInput();
        held.Key("AltLeft", down: true);
        held.Key("KeyA", down: true);
        held.Key("KeyA", down: false);
        held.Pointer(100, 200, 1);

        var release = held.Release(keys: true);

        Assert.Equal("AltLeft", Assert.Single(release.Keys));
        Assert.Equal<(uint, uint)?>((100u, 200u), release.Pointer);
        var again = held.Release(keys: true);
        Assert.Empty(again.Keys);
        Assert.Null(again.Pointer);
    }

    [Fact]
    public void Release_PointerOnly_KeepsTheKeys()
    {
        var held = new HeldInput();
        held.Key("ShiftLeft", down: true);
        held.Pointer(5, 6, 1);

        var pointerOnly = held.Release(keys: false);

        Assert.Empty(pointerOnly.Keys);
        Assert.Equal<(uint, uint)?>((5u, 6u), pointerOnly.Pointer);
        Assert.Equal("ShiftLeft", Assert.Single(held.Release(keys: true).Keys));
    }

    [Fact]
    public void Release_AfterANormalClick_HasNoPointer()
    {
        var held = new HeldInput();
        held.Pointer(1, 1, 1);
        held.Pointer(1, 1, 0);

        Assert.Null(held.Release(keys: false).Pointer);
    }
}
