// SPDX-License-Identifier: AGPL-3.0-only
// Copyright (C) MK-ITSolutions and contributors

using MKITS.SupportSuite.Server.Features.Notifications;

namespace MKITS.SupportSuite.Server.Features.Identity;

/// <summary>
/// <c>dotnet MKITS.SupportSuite.Server.dll recover-admin &lt;user name&gt;</c>: runs <see cref="AdminRecovery"/> and exits
/// without starting the web server (ADR-0038). Works while the server is running – both use the same database.
/// </summary>
public static class AdminRecoveryCommand
{
    public const string Verb = "recover-admin";

    public static bool IsRequested(IReadOnlyList<string> args) =>
        args is { Count: > 0 } && string.Equals(args[0], Verb, StringComparison.Ordinal);

    /// <summary>Exit code 0 on success, 1 if the account cannot be recovered, 2 on wrong usage.</summary>
    public static async Task<int> RunAsync(IServiceProvider services, IReadOnlyList<string> args, TextWriter output, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(services);
        ArgumentNullException.ThrowIfNull(args);
        ArgumentNullException.ThrowIfNull(output);

        if (args.Count != 2 || string.IsNullOrWhiteSpace(args[1]))
        {
            await output.WriteLineAsync($"Usage: dotnet MKITS.SupportSuite.Server.dll {Verb} <user name>").ConfigureAwait(false);
            return 2;
        }

        // A command line must not hang for minutes on a mail server that is down: one attempt per Admin.
        services.GetRequiredService<AdminNotificationDispatcher>().RetryDelays = [];

        using var scope = services.CreateScope();
        var result = await scope.ServiceProvider.GetRequiredService<AdminRecovery>().RecoverAsync(args[1], cancellationToken).ConfigureAwait(false);
        var message = result.Status switch
        {
            AdminRecoveryStatus.Recovered =>
                $"""
                The account "{args[1].Trim()}" has been recovered.
                New password (shown once): {result.Password}
                Log in with it, then set up two-factor authentication again and change the password.
                All Admins have been told by e-mail (if e-mail is configured).
                """,
            AdminRecoveryStatus.NotFound => $"There is no account \"{args[1].Trim()}\".",
            AdminRecoveryStatus.NotAdmin => $"\"{args[1].Trim()}\" is not an administrator; an Admin can reset that account in the web interface.",
            _ => "Recovery failed: " + string.Join("; ", result.Errors ?? []),
        };
        await output.WriteLineAsync(message).ConfigureAwait(false);
        if (result.Status == AdminRecoveryStatus.Recovered)
        {
            foreach (var warning in result.Errors ?? [])
            {
                await output.WriteLineAsync("Warning: " + warning).ConfigureAwait(false);
            }
        }

        return result.Status == AdminRecoveryStatus.Recovered ? 0 : 1;
    }
}
