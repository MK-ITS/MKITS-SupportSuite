// SPDX-License-Identifier: AGPL-3.0-only
// Copyright (C) MK-ITSolutions and contributors

using MKITS.SupportSuite.Agent.Core.Sessions;
using MKITS.SupportSuite.Common.Protocol.V0;

namespace MKITS.SupportSuite.Agent.Core.Features;

/// <summary>Shows chat messages to the end user (chat window / notification).</summary>
public interface IChatPresenter
{
    void ShowMessage(string author, string text, DateTimeOffset timestamp);
}

/// <summary>
/// Chat between the end user and the supporters. Messages the end user writes while no supporter is connected (before
/// the first one joins, or while the connection is being resumed) are kept and delivered to the next supporter that
/// connects – they used to vanish while the end user's window showed them as sent.
/// </summary>
public sealed class ChatHandler(IChatPresenter presenter, TimeProvider? timeProvider = null) : ISessionChannelHandler
{
    internal const int MaxTextLength = 4000;
    internal const int MaxAuthorLength = 100;

    /// <summary>Messages kept while no supporter is connected; older ones are dropped beyond this.</summary>
    internal const int MaxPending = 20;

    /// <summary>
    /// Lines a chat window keeps; older ones are removed, as in the viewers. Messages can arrive for hours (or, from a
    /// misbehaving peer, as fast as the relay allows) and must not grow the window's memory without bound.
    /// </summary>
    public const int MaxShownLines = 500;

    private readonly TimeProvider _timeProvider = timeProvider ?? TimeProvider.System;
    private readonly Queue<ChatMessage> _pending = new();
    private readonly Lock _gate = new();

    public Task HandleAsync(ISessionContext context, string viewerId, SessionPayload payload, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(context);
        ArgumentNullException.ThrowIfNull(payload);

        if (payload.BodyCase == SessionPayload.BodyOneofCase.ChatMessage && !string.IsNullOrWhiteSpace(payload.ChatMessage.Text))
        {
            var message = payload.ChatMessage;

            // The author is the name the server reported for this viewer: a viewer could otherwise sign as another
            // supporter or as the application itself. The timestamp is the arrival time: a peer's clock is not trusted.
            var author = context.DisplayNameOf(viewerId) ?? message.Author;
            presenter.ShowMessage(Truncate(author, MaxAuthorLength), Truncate(message.Text, MaxTextLength), _timeProvider.GetUtcNow());
        }

        return Task.CompletedTask;
    }

    /// <summary>
    /// Sends a message typed by the end user to all supporters. Returns <c>false</c> if no supporter is connected right
    /// now: the message is kept and goes to the next one that connects (the window can say so).
    /// </summary>
    public async Task<bool> SendAsync(ISessionContext context, string author, string text, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(context);
        if (string.IsNullOrWhiteSpace(text))
        {
            return true;
        }

        var message = new ChatMessage
        {
            Author = Truncate(author, MaxAuthorLength),
            Text = Truncate(text, MaxTextLength),
            TimestampMs = (ulong)_timeProvider.GetUtcNow().ToUnixTimeMilliseconds(),
        };
        lock (_gate)
        {
            // Checked under the lock that the flush takes too: a supporter becoming ready meanwhile gets it from there.
            if (context.ReadyViewerIds.Count == 0)
            {
                _pending.Enqueue(message);
                while (_pending.Count > MaxPending)
                {
                    _pending.Dequeue();
                }

                return false;
            }
        }

        await context.SendAsync(null, new SessionPayload { ChatMessage = message }, cancellationToken).ConfigureAwait(false);
        return true;
    }

    /// <summary>A supporter connected: it gets what the end user wrote while nobody was there.</summary>
    public async Task OnViewerReadyAsync(ISessionContext context, string viewerId, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(context);
        List<ChatMessage> pending;
        lock (_gate)
        {
            pending = [.. _pending];
            _pending.Clear();
        }

        foreach (var message in pending)
        {
            await context.SendAsync(viewerId, new SessionPayload { ChatMessage = message }, cancellationToken).ConfigureAwait(false);
        }
    }

    private static string Truncate(string value, int maxLength) => value.Length <= maxLength ? value : value[..maxLength];
}
