// SPDX-License-Identifier: AGPL-3.0-only
// Copyright (C) MK-ITSolutions and contributors

using System.Collections.Concurrent;
using MKITS.SupportSuite.Common.Protocol.V0;

namespace MKITS.SupportSuite.Agent.Core.Bridge;

/// <summary>
/// The shells and file transfers that live in the session window (the user-session process), learned from the payloads
/// the bridge passes on in both directions – so the viewers can be told when that process goes away (the user logged
/// off, it crashed) instead of waiting for a terminal or a transfer that will never continue.
/// </summary>
internal sealed class SessionWindowWork
{
    /// <summary>Exit code reported for a shell whose process went away: 128 + SIGHUP, the shell convention for "hung up".</summary>
    internal const int HungUpExitCode = 129;

    /// <summary><c>FileCancel.reason</c> for a transfer whose process went away (as for other I/O failures).</summary>
    internal const string LostReason = "io";

    private readonly ConcurrentDictionary<(string Viewer, string Id), byte> _shells = new();
    private readonly ConcurrentDictionary<(string Viewer, string Id), byte> _transfers = new();

    /// <summary>A payload between a viewer and the session window, in either direction.</summary>
    public void Observe(string viewerId, SessionPayload payload)
    {
        switch (payload.BodyCase)
        {
            case SessionPayload.BodyOneofCase.ShellOpen:
                _shells.TryAdd((viewerId, payload.ShellOpen.ShellId), 0);
                break;
            case SessionPayload.BodyOneofCase.ShellExit:
                _shells.TryRemove((viewerId, payload.ShellExit.ShellId), out _);
                break;
            case SessionPayload.BodyOneofCase.FileOffer:
                _transfers.TryAdd((viewerId, payload.FileOffer.TransferId), 0);
                break;
            case SessionPayload.BodyOneofCase.FileDecision when !payload.FileDecision.Accepted:
                _transfers.TryRemove((viewerId, payload.FileDecision.TransferId), out _);
                break;
            case SessionPayload.BodyOneofCase.FileCancel:
                _transfers.TryRemove((viewerId, payload.FileCancel.TransferId), out _);
                break;
            // Not at FileComplete: the sender still waits for the receiver's confirmation (protocol 0.8).
            case SessionPayload.BodyOneofCase.FileAck when payload.FileAck.Saved:
                _transfers.TryRemove((viewerId, payload.FileAck.TransferId), out _);
                break;
            default:
                break;
        }
    }

    /// <summary>The viewer left: the session window closes its shells and transfers itself.</summary>
    public void ViewerGone(string viewerId)
    {
        foreach (var key in _shells.Keys.Where(k => k.Viewer == viewerId))
        {
            _shells.TryRemove(key, out _);
        }

        foreach (var key in _transfers.Keys.Where(k => k.Viewer == viewerId))
        {
            _transfers.TryRemove(key, out _);
        }
    }

    /// <summary>The session window went away: what each viewer must be told, and nothing is tracked any more.</summary>
    public IReadOnlyList<(string ViewerId, SessionPayload Payload)> TakeEndings()
    {
        var endings = new List<(string, SessionPayload)>();
        foreach (var (viewer, id) in _shells.Keys)
        {
            if (_shells.TryRemove((viewer, id), out _))
            {
                endings.Add((viewer, new SessionPayload { ShellExit = new ShellExit { ShellId = id, ExitCode = HungUpExitCode } }));
            }
        }

        foreach (var (viewer, id) in _transfers.Keys)
        {
            if (_transfers.TryRemove((viewer, id), out _))
            {
                endings.Add((viewer, new SessionPayload { FileCancel = new FileCancel { TransferId = id, Reason = LostReason } }));
            }
        }

        return endings;
    }

    public void Clear()
    {
        _shells.Clear();
        _transfers.Clear();
    }
}
