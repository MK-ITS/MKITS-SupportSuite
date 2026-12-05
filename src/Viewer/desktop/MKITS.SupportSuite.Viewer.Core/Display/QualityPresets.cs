// SPDX-License-Identifier: AGPL-3.0-only
// Copyright (C) MK-ITSolutions and contributors

using MKITS.SupportSuite.Common.Protocol.V0;

namespace MKITS.SupportSuite.Viewer.Core.Display;

/// <summary>Quality presets of the toolbar – the same values as the browser viewer (9.3).</summary>
public enum QualityPreset
{
    /// <summary>Slow or metered connections.</summary>
    Speed,

    /// <summary>The default.</summary>
    Balanced,

    /// <summary>Smooth and sharp, several times the bandwidth.</summary>
    Best,
}

public static class QualityPresets
{
    /// <summary>
    /// The <c>QualitySettings</c> for a preset. <paramref name="codecs"/> are the codecs this viewer decodes, most
    /// preferred first; empty means JPEG only. Sending the settings again also asks the agent for a keyframe.
    /// </summary>
    public static QualitySettings For(QualityPreset preset, IEnumerable<VideoCodec>? codecs = null)
    {
        var settings = preset switch
        {
            QualityPreset.Speed => new QualitySettings { MaxFps = 10, PreferQuality = false },
            QualityPreset.Best => new QualitySettings { MaxFps = 30, PreferQuality = true },
            _ => new QualitySettings { MaxFps = 15, PreferQuality = false },
        };
        if (codecs is not null)
        {
            settings.Codecs.AddRange(codecs);
        }

        return settings;
    }
}
