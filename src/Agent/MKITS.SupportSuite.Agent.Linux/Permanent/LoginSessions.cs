// SPDX-License-Identifier: AGPL-3.0-only
// Copyright (C) MK-ITSolutions and contributors

using System.Diagnostics;
using System.Globalization;

namespace MKITS.SupportSuite.Agent.Linux.Permanent;

/// <summary>A systemd-logind session (<c>loginctl show-session</c>).</summary>
internal sealed record LoginSession(string Id, uint Uid, string UserName, string Type, string Display, bool Active, bool Remote, string Class)
{
    public bool IsLocalUserSession => Active && !Remote && Class == "user";

    /// <summary>The display manager's login screen (GDM, LightDM, SDDM) on the local seat.</summary>
    public bool IsLocalGreeter => Active && !Remote && Class == "greeter";
}

/// <summary>Finds the session of the user sitting in front of the machine (systemd-logind via <c>loginctl</c>).</summary>
internal static class LoginSessions
{
    private static readonly TimeSpan CommandTimeout = TimeSpan.FromSeconds(5);

    private static readonly LoginSessionReader Reader = new(Run);

    /// <summary>All sessions; empty if logind is not available (containers, minimal servers).</summary>
    public static IReadOnlyList<LoginSession> Query() => Reader.Query();

    /// <summary>The first column of <c>loginctl list-sessions --no-legend</c>; only plausible ids.</summary>
    internal static IEnumerable<string> ParseSessionIds(string output) =>
        output.Split('\n', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)
            .Select(line => line.Split(' ', 2, StringSplitOptions.RemoveEmptyEntries)[0])
            .Where(id => id.Length <= 32 && id.All(c => char.IsAsciiLetterOrDigit(c) || c is '-' or '_'));

    /// <summary>Parses the <c>Key=Value</c> lines of <c>loginctl show-session</c>.</summary>
    internal static LoginSession? ParseSession(string output)
    {
        var values = new Dictionary<string, string>(StringComparer.Ordinal);
        foreach (var line in output.Split('\n', StringSplitOptions.RemoveEmptyEntries))
        {
            var equals = line.IndexOf('=', StringComparison.Ordinal);
            if (equals > 0)
            {
                values[line[..equals]] = line[(equals + 1)..].Trim();
            }
        }

        if (!values.TryGetValue("Id", out var id) || !values.TryGetValue("User", out var user)
            || !uint.TryParse(user, NumberStyles.None, CultureInfo.InvariantCulture, out var uid))
        {
            return null;
        }

        return new LoginSession(
            id,
            uid,
            values.GetValueOrDefault("Name", string.Empty),
            values.GetValueOrDefault("Type", string.Empty),
            values.GetValueOrDefault("Display", string.Empty),
            values.GetValueOrDefault("Active") == "yes",
            values.GetValueOrDefault("Remote") == "yes",
            values.GetValueOrDefault("Class", string.Empty));
    }

    /// <summary>The active local graphical session (X11 or Wayland), preferring X11; <c>null</c> if nobody is logged on graphically.</summary>
    internal static LoginSession? SelectGraphical(IEnumerable<LoginSession> sessions) =>
        sessions.Where(s => s.IsLocalUserSession && (s.Type is "x11" or "wayland") && s.Uid != 0)
            .OrderBy(s => s.Type == "x11" ? 0 : 1)
            .FirstOrDefault();

    /// <summary>
    /// What the screen shows: the logged-on user's session, or else the login screen if it runs on X11 (11.3). Wayland
    /// login screens (GDM's default) offer no way in – no portal without a user session.
    /// </summary>
    internal static LoginSession? SelectScreen(IEnumerable<LoginSession> sessions)
    {
        var list = sessions.ToList();
        return SelectGraphical(list) ?? list.FirstOrDefault(s => s.IsLocalGreeter && s.Type == "x11" && s.Uid != 0);
    }

    /// <summary>What <c>loginctl</c> prints; <c>null</c> if it failed or is not installed.</summary>
    /// <exception cref="TimeoutException">No answer in time.</exception>
    private static string? Run(string[] arguments)
    {
        var start = new ProcessStartInfo("loginctl")
        {
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            UseShellExecute = false,
        };
        foreach (var argument in arguments)
        {
            start.ArgumentList.Add(argument);
        }

        try
        {
            using var process = Process.Start(start);
            if (process is null)
            {
                return null;
            }

            var output = process.StandardOutput.ReadToEndAsync();
            _ = process.StandardError.ReadToEndAsync();
            if (!process.WaitForExit(CommandTimeout))
            {
                process.Kill();
                throw new TimeoutException();
            }

            return process.ExitCode == 0 ? output.GetAwaiter().GetResult() : null;
        }
        catch (Exception ex) when (ex is System.ComponentModel.Win32Exception or InvalidOperationException or IOException)
        {
            return null; // loginctl not installed
        }
    }
}

/// <summary>
/// Asks logind for the sessions. If it does not answer, the last answer holds: a computer that is so busy that
/// <c>loginctl</c> takes many seconds is just where support is needed, and "nobody is logged on" would end the picture,
/// the terminals and the file transfers in the user's session.
/// </summary>
/// <param name="run">Runs <c>loginctl</c> with arguments; <c>null</c> if it failed, <see cref="TimeoutException"/> if it took too long.</param>
internal sealed class LoginSessionReader(Func<string[], string?> run)
{
    private readonly Lock _gate = new();
    private IReadOnlyList<LoginSession> _last = [];

    /// <summary>One at a time: a slow answer must not replace a newer one, and the computer is busy enough.</summary>
    public IReadOnlyList<LoginSession> Query()
    {
        lock (_gate)
        {
            try
            {
                if (run(["list-sessions", "--no-legend"]) is { } list)
                {
                    _last = Details(list);
                }

                // Otherwise logind is being restarted; without logind there never was an answer.
            }
            catch (TimeoutException)
            {
                // the last answer holds
            }

            return _last;
        }
    }

    private List<LoginSession> Details(string list)
    {
        var sessions = new List<LoginSession>();
        foreach (var id in LoginSessions.ParseSessionIds(list))
        {
            // No details: it ended just now and is missing from the next list, or the call failed. Either way what was
            // known of it holds until then.
            var session = run(["show-session", id]) is { } details ? LoginSessions.ParseSession(details) : _last.FirstOrDefault(s => s.Id == id);
            if (session is not null)
            {
                sessions.Add(session);
            }
        }

        return sessions;
    }
}
