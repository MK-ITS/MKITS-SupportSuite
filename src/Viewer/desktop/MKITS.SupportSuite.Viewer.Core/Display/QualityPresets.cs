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
    /// <summary>Frames per second while nobody watches (window minimized), as the browser viewer's background tab.</summary>
    public const uint BackgroundFps = 1;

    /// <summary>
    /// The <c>QualitySettings</c> for a preset. <paramref name="codecs"/> are the codecs this viewer decodes, most
    /// preferred first; empty means JPEG only. Sending the settings again also asks the agent for a keyframe. With
    /// <paramref name="background"/> the frame rate drops to <see cref="BackgroundFps"/>: the customer's connection and
    /// both computers need not carry a picture nobody looks at.
    /// </summary>
    public static QualitySettings For(QualityPreset preset, IEnumerable<VideoCodec>? codecs = null, bool background = false)
    {
        var settings = preset switch
        {
            QualityPreset.Speed => new QualitySettings { MaxFps = 10, PreferQuality = false },
            QualityPreset.Best => new QualitySettings { MaxFps = 30, PreferQuality = true },
            _ => new QualitySettings { MaxFps = 15, PreferQuality = false },
        };
        if (background)
        {
            settings.MaxFps = Math.Min(settings.MaxFps, BackgroundFps);
        }

        if (codecs is not null)
        {
            settings.Codecs.AddRange(codecs);
        }

        return settings;
    }
}
