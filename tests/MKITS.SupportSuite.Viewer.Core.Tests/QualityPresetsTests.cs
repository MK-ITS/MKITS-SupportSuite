// SPDX-License-Identifier: AGPL-3.0-only
// Copyright (C) MK-ITSolutions and contributors

using MKITS.SupportSuite.Common.Protocol.V0;
using MKITS.SupportSuite.Viewer.Core.Display;

namespace MKITS.SupportSuite.Viewer.Core.Tests;

public sealed class QualityPresetsTests
{
    [Theory]
    [InlineData(QualityPreset.Speed, 10u, false)]
    [InlineData(QualityPreset.Balanced, 15u, false)]
    [InlineData(QualityPreset.Best, 30u, true)]
    public void For_MatchesTheBrowserViewer(QualityPreset preset, uint fps, bool preferQuality)
    {
        var settings = QualityPresets.For(preset);

        Assert.Equal(fps, settings.MaxFps);
        Assert.Equal(preferQuality, settings.PreferQuality);
        Assert.Empty(settings.Codecs); // JPEG only
    }

    [Fact]
    public void For_Background_DropsOnlyTheFrameRate()
    {
        var settings = QualityPresets.For(QualityPreset.Best, background: true);

        Assert.Equal(QualityPresets.BackgroundFps, settings.MaxFps);
        Assert.True(settings.PreferQuality);
    }

    [Fact]
    public void For_AnnouncesCodecsInOrder()
    {
        var settings = QualityPresets.For(QualityPreset.Balanced, [VideoCodec.H264, VideoCodec.Jpeg]);

        Assert.Equal([VideoCodec.H264, VideoCodec.Jpeg], settings.Codecs);
    }
}
