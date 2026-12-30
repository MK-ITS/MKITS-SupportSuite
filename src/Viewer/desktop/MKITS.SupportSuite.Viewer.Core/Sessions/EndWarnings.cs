// SPDX-License-Identifier: AGPL-3.0-only
// Copyright (C) MK-ITSolutions and contributors

namespace MKITS.SupportSuite.Viewer.Core.Sessions;

/// <summary>
/// When to warn that the server will end the session for its maximum duration – the same rules as the browser viewer's
/// <c>ending.ts</c>: 15, 5 and 1 minutes before the end, and at once if the viewer opens later than 15 minutes before it.
/// </summary>
public static class EndWarnings
{
    private static readonly int[] WarnMinutes = [15, 5, 1];

    /// <param name="endsIn">Time left when the launch link was made (<c>ViewerLaunchLink.EndsIn</c>).</param>
    /// <returns>Delays from now, each with the minutes to say.</returns>
    public static IReadOnlyList<(TimeSpan After, int Minutes)> For(TimeSpan endsIn)
    {
        if (endsIn <= TimeSpan.Zero)
        {
            return [];
        }

        var warnings = new List<(TimeSpan After, int Minutes)>();
        var nowMinutes = (int)Math.Ceiling(endsIn.TotalMinutes);
        if (nowMinutes <= WarnMinutes[0] && !WarnMinutes.Contains(nowMinutes))
        {
            warnings.Add((TimeSpan.Zero, nowMinutes));
        }

        foreach (var minutes in WarnMinutes)
        {
            var after = endsIn - TimeSpan.FromMinutes(minutes);
            if (after >= TimeSpan.Zero)
            {
                warnings.Add((after, minutes));
            }
            else if (minutes == nowMinutes)
            {
                warnings.Add((TimeSpan.Zero, minutes));
            }
        }

        return warnings;
    }
}
