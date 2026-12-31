// SPDX-License-Identifier: AGPL-3.0-only
// Copyright (C) MK-ITSolutions and contributors

using Avalonia.Input;
using MKITS.SupportSuite.Agent.Linux.Platform;

namespace MKITS.SupportSuite.Agent.Linux.Tests;

public sealed class SecretClipboardTests
{
    [Fact]
    public void IsMarked_OnlyWithThePasswordManagersHint()
    {
        Assert.True(SecretClipboard.IsMarked([DataFormat.Text, DataFormat.CreateBytesPlatformFormat("x-kde-passwordManagerHint")]));
        Assert.False(SecretClipboard.IsMarked([DataFormat.Text, DataFormat.CreateBytesPlatformFormat("text/html")]));
        Assert.False(SecretClipboard.IsMarked([]));
    }
}
