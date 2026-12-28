// SPDX-License-Identifier: AGPL-3.0-only
// Copyright (C) MK-ITSolutions and contributors

using MKITS.SupportSuite.Agent.Core.Sessions;
using MKITS.SupportSuite.Common.Protocol;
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
    /// <summary>The chat channel needs the <c>view</c> permission (docs/protocol.md §5).</summary>
    private const ViewerPermissions ChatPermission = ViewerPermissions.View;

    private readonly Queue<ChatMessage> _pending = new(); // only touched in turn (InTurnAsync)
    private readonly Lock _gate = new();
    private Task _turn = Task.CompletedTask;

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
    /// Sends a message typed by the end user to all supporters. Returns <c>false</c> if no supporter who may read the
    /// chat is connected right now: the message is kept and goes to the next one that connects (the window can say so).
    /// </summary>
    public Task<bool> SendAsync(ISessionContext context, string author, string text, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(context);
        if (string.IsNullOrWhiteSpace(text))
        {
            return Task.FromResult(true);
        }

        var message = new ChatMessage
        {
            Author = Truncate(author, MaxAuthorLength),
            Text = Truncate(text, MaxTextLength),
            TimestampMs = (ulong)_timeProvider.GetUtcNow().ToUnixTimeMilliseconds(),
        };
        return InTurnAsync(async () =>
        {
            if (context.ReadyViewerIdsWith(ChatPermission).Count == 0)
            {
                _pending.Enqueue(message);
                while (_pending.Count > MaxPending)
                {
                    _pending.Dequeue();
                }

                return false;
            }

            // Older kept messages first (normally the flush of the viewer that just connected already sent them).
            _pending.Enqueue(message);
            await FlushAsync(context, viewerId: null, cancellationToken).ConfigureAwait(false);
            return true;
        });
    }

    /// <summary>A supporter connected: it gets what the end user wrote while nobody was there.</summary>
    public Task OnViewerReadyAsync(ISessionContext context, string viewerId, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(context);
        return InTurnAsync(async () =>
        {
            // A viewer that may not read the chat would drop them: keep them for one that may.
            if (context.ReadyViewerIdsWith(ChatPermission).Contains(viewerId))
            {
                await FlushAsync(context, viewerId, cancellationToken).ConfigureAwait(false);
            }

            return true;
        });
    }

    /// <summary>Sends the kept messages in order; each leaves the queue only once it was sent.</summary>
    private async Task FlushAsync(ISessionContext context, string? viewerId, CancellationToken cancellationToken)
    {
        while (_pending.TryPeek(out var message))
        {
            await context.SendAsync(viewerId, new SessionPayload { ChatMessage = message }, cancellationToken).ConfigureAwait(false);
            _pending.Dequeue();
        }
    }

    /// <summary>
    /// Runs sends and flushes one after the other, so kept messages reach a supporter before newer ones and the queue
    /// is touched by one of them at a time (an async lock without a disposable semaphore).
    /// </summary>
    private async Task<bool> InTurnAsync(Func<Task<bool>> work)
    {
        var done = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        Task previous;
        lock (_gate)
        {
            previous = _turn;
            _turn = done.Task;
        }

        try
        {
            await previous.ConfigureAwait(false);
            return await work().ConfigureAwait(false);
        }
        finally
        {
            done.SetResult();
        }
    }

    private static string Truncate(string value, int maxLength) => value.Length <= maxLength ? value : value[..maxLength];
}
