// SPDX-License-Identifier: AGPL-3.0-only
// Copyright (C) MK-ITSolutions and contributors

using MKITS.SupportSuite.Agent.Core.Sessions;
using MKITS.SupportSuite.Common.Protocol.V0;

namespace MKITS.SupportSuite.Agent.Core.Features;

/// <summary>Captures JPEG stills of the screen for the session recording (ADR-0031).</summary>
public interface IRecordingStillSource
{
    /// <summary>A JPEG still of the primary monitor, or <c>null</c> if this source cannot capture (right now).</summary>
    EncodedFrame? CaptureStill(CancellationToken cancellationToken);
}

/// <summary>Finds the still sources among a session's channel handlers.</summary>
public static class RecordingStills
{
    /// <summary>
    /// The first still any of the handlers' sources gives, asked in order – e.g. the service's own screen
    /// (wrapped in a <see cref="SwitchableHandler"/>) and the user's session for Wayland; <c>null</c> without sources.
    /// </summary>
    public static Func<CancellationToken, EncodedFrame?>? From(IEnumerable<ISessionChannelHandler> handlers)
    {
        ArgumentNullException.ThrowIfNull(handlers);
        var sources = handlers.OfType<IRecordingStillSource>().ToList();
        return sources.Count == 0 ? null : cancellationToken => First(sources, cancellationToken);
    }

    internal static EncodedFrame? First(IEnumerable<IRecordingStillSource> sources, CancellationToken cancellationToken)
    {
        foreach (var source in sources)
        {
            if (source.CaptureStill(cancellationToken) is { } still)
            {
                return still;
            }
        }

        return null;
    }

    /// <summary>Whether a still from an untrusted process (the user's session) is plausible: JPEG, sane size.</summary>
    internal static bool IsPlausible(EncodedFrame still) =>
        still.Codec == VideoCodec.Jpeg
        && still.Width is > 0 and <= 16384
        && still.Height is > 0 and <= 16384
        && still.Data.Length is > 0 and <= ScreenStreamer.MaxStillSize;
}
