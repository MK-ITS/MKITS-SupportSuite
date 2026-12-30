// SPDX-License-Identifier: AGPL-3.0-only
// Copyright (C) MK-ITSolutions and contributors

using System.Collections.Concurrent;
using System.Runtime.ExceptionServices;
using Microsoft.Extensions.Logging;
using MKITS.SupportSuite.Agent.Core.Logging;
using MKITS.SupportSuite.Common.Protocol.V0;

namespace MKITS.SupportSuite.Agent.Core.Sessions;

/// <summary>
/// Calls the channel handlers of a session one after the other. If one fails (the clipboard is locked, a device is gone,
/// a mistake in the code), the others and the session go on. Without this, the exception ended the connection – and the
/// installed agent's service, or the session window – for every supporter. Logged as an error once per handler and
/// session: a viewer sends hundreds of payloads a minute.
/// </summary>
internal sealed class ChannelHandlers(IReadOnlyList<ISessionChannelHandler> handlers, ILogger log)
{
    private readonly ConcurrentDictionary<string, bool> _failed = new(StringComparer.Ordinal);

    public Task ViewerReadyAsync(ISessionContext context, string viewerId, CancellationToken cancellationToken) =>
        EachAsync("viewer ready", handler => handler.OnViewerReadyAsync(context, viewerId, cancellationToken), cancellationToken);

    public Task PayloadAsync(ISessionContext context, string viewerId, SessionPayload payload, CancellationToken cancellationToken) =>
        EachAsync(payload.BodyCase.ToString(), handler => handler.HandleAsync(context, viewerId, payload, cancellationToken), cancellationToken);

    /// <summary>Every handler hears of it, also after a failure: they release held keys, transfers and shells.</summary>
    public void ViewerGone(string viewerId)
    {
        foreach (var handler in handlers)
        {
            try
            {
                handler.OnViewerGone(viewerId);
            }
            catch (Exception ex)
            {
                OnFailed(handler, "viewer gone", ex);
            }
        }
    }

    /// <summary>The session is over: the next one logs failures as errors again.</summary>
    public void Reset() => _failed.Clear();

    /// <summary>
    /// For handlers made of others, which have no log: calls <paramref name="call"/> for all of <paramref name="inner"/>
    /// and throws only then, so one failure does not keep the rest from running.
    /// </summary>
    public static async Task AllAsync(IEnumerable<ISessionChannelHandler> inner, Func<ISessionChannelHandler, Task> call, CancellationToken cancellationToken)
    {
        List<Exception>? errors = null;
        foreach (var handler in inner)
        {
            try
            {
                await call(handler).ConfigureAwait(false);
            }
            catch (Exception ex) when (!cancellationToken.IsCancellationRequested)
            {
                (errors ??= []).Add(ex);
            }
        }

        ThrowIfAny(errors);
    }

    /// <summary>As <see cref="AllAsync"/>, for a viewer that left.</summary>
    public static void AllGone(IEnumerable<ISessionChannelHandler> inner, string viewerId)
    {
        List<Exception>? errors = null;
        foreach (var handler in inner)
        {
            try
            {
                handler.OnViewerGone(viewerId);
            }
            catch (Exception ex)
            {
                (errors ??= []).Add(ex);
            }
        }

        ThrowIfAny(errors);
    }

    private async Task EachAsync(string what, Func<ISessionChannelHandler, Task> call, CancellationToken cancellationToken)
    {
        foreach (var handler in handlers)
        {
            try
            {
                await call(handler).ConfigureAwait(false);
            }
            catch (Exception ex) when (!cancellationToken.IsCancellationRequested)
            {
                OnFailed(handler, what, ex);
            }
        }
    }

    private void OnFailed(ISessionChannelHandler handler, string what, Exception exception)
    {
        var name = handler.GetType().Name;
        if (_failed.TryAdd(name, true))
        {
            log.HandlerFailed(name, what, exception);
        }
        else
        {
            log.HandlerFailedAgain(name, what, exception);
        }
    }

    private static void ThrowIfAny(List<Exception>? errors)
    {
        if (errors is [var single])
        {
            ExceptionDispatchInfo.Throw(single);
        }

        if (errors is not null)
        {
            throw new AggregateException(errors);
        }
    }
}
