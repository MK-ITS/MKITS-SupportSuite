// SPDX-License-Identifier: AGPL-3.0-only
// Copyright (C) MK-ITSolutions and contributors

using MKITS.SupportSuite.Common.Timing;

namespace MKITS.SupportSuite.Server.Features.Identity;

/// <summary>
/// When the Admin last confirmed a sensitive action with a two-factor code (security concept T4). Scoped, so in an
/// interactive page it lives as long as the circuit: someone who takes over the cookie opens a new circuit and must
/// confirm on their own; someone at an unattended screen must confirm again after <see cref="Validity"/>.
/// </summary>
public sealed class StepUpState(TimeProvider timeProvider)
{
    /// <summary>How long one confirmation covers further sensitive actions.</summary>
    public static readonly TimeSpan Validity = TimeSpan.FromMinutes(10);

    private DateTimeOffset? _confirmedAt;

    public bool IsFresh => _confirmedAt is { } at && timeProvider.GetSteadyTime() - at < Validity;

    public void MarkConfirmed() => _confirmedAt = timeProvider.GetSteadyTime();

    /// <summary>Forgets the confirmation (the account or address is no longer allowed to act).</summary>
    public void Clear() => _confirmedAt = null;
}
