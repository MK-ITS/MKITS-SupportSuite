// SPDX-License-Identifier: AGPL-3.0-only
// Copyright (C) MK-ITSolutions and contributors

namespace MKITS.SupportSuite.Server.Features.Relay;

/// <summary>
/// Ends the live sessions when the server stops (<see cref="SessionHub.ShutdownAsync"/>). It runs on
/// <see cref="IHostApplicationLifetime.ApplicationStopping"/>, before the web server waits for the open WebSockets –
/// a hosted service's own stop would come after that wait.
/// </summary>
public sealed class RelayShutdown(IHostApplicationLifetime lifetime, SessionHub hub) : IHostedService
{
    /// <summary>Well within Docker's default 10 s before it kills the container.</summary>
    internal static readonly TimeSpan Timeout = TimeSpan.FromSeconds(5);

    private CancellationTokenRegistration _registration;

    public Task StartAsync(CancellationToken cancellationToken)
    {
        _registration = lifetime.ApplicationStopping.Register(EndSessions);
        return Task.CompletedTask;
    }

    public Task StopAsync(CancellationToken cancellationToken) => _registration.DisposeAsync().AsTask();

    private void EndSessions()
    {
        using var timeout = new CancellationTokenSource(Timeout);
        try
        {
            // ApplicationStopping callbacks run synchronously; blocking here is what delays the web server's wait.
            hub.ShutdownAsync(timeout.Token).GetAwaiter().GetResult();
        }
        catch (OperationCanceledException)
        {
            // The rest ends with the connections; the next start marks the sessions ended.
        }
    }
}
