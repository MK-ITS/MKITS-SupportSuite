// SPDX-License-Identifier: AGPL-3.0-only
// Copyright (C) MK-ITSolutions and contributors

using System.Collections.Concurrent;
using MKITS.SupportSuite.Common.Protocol.V0;

namespace MKITS.SupportSuite.Agent.Core.Features;

/// <summary>
/// Each viewer's last view settings – the monitor it shows and its quality settings (codec, frame rate). A viewer
/// sends them only when it starts or the supporter changes them, so a screen handler that takes the viewer over later
/// (a hand-over between the service and the session window) gets them replayed, or it would stream the primary
/// monitor as JPEG while the viewer still shows its selection.
/// </summary>
public sealed class ViewSettings
{
    /// <summary>Bound for repeating a replay while the viewer keeps changing its settings.</summary>
    internal const int MaxReplays = 4;

    /// <summary>In replay order: the monitor first, then the settings (which also ask for a fresh keyframe).</summary>
    private static readonly SessionPayload.BodyOneofCase[] Kinds =
        [SessionPayload.BodyOneofCase.SelectMonitor, SessionPayload.BodyOneofCase.QualitySettings];

    private readonly ConcurrentDictionary<(string Viewer, SessionPayload.BodyOneofCase Kind), SessionPayload> _latest = new();

    /// <summary>Keeps <paramref name="payload"/> if it is a view setting.</summary>
    public void Remember(string viewerId, SessionPayload payload)
    {
        ArgumentNullException.ThrowIfNull(payload);
        if (Kinds.Contains(payload.BodyCase))
        {
            _latest[(viewerId, payload.BodyCase)] = payload;
        }
    }

    public void Forget(string viewerId)
    {
        foreach (var kind in Kinds)
        {
            _latest.TryRemove((viewerId, kind), out _);
        }
    }

    public void Clear() => _latest.Clear();

    /// <summary>
    /// Applies the viewer's last settings. A newer one can arrive meanwhile and be applied live first: then the replay
    /// repeats with it, so the newest is always applied last.
    /// </summary>
    public async Task ReplayAsync(string viewerId, Func<SessionPayload, Task> apply)
    {
        ArgumentNullException.ThrowIfNull(apply);
        foreach (var kind in Kinds)
        {
            SessionPayload? applied = null;
            for (var round = 0; round < MaxReplays && _latest.TryGetValue((viewerId, kind), out var latest) && !ReferenceEquals(latest, applied); round++)
            {
                await apply(latest).ConfigureAwait(false);
                applied = latest;
            }
        }
    }
}
