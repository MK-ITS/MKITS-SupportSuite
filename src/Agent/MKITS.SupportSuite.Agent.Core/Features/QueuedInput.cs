// SPDX-License-Identifier: AGPL-3.0-only
// Copyright (C) MK-ITSolutions and contributors

using System.Runtime.ExceptionServices;
using MKITS.SupportSuite.Agent.Core.Sessions;
using MKITS.SupportSuite.Common.Protocol.V0;

namespace MKITS.SupportSuite.Agent.Core.Features;

/// <summary>
/// Carries out the supporters' input (<paramref name="input"/>, an <see cref="InputHandler"/>) in order, but not in the loop
/// that receives all messages of the connection. Input can take long: a slow computer, a desktop that does not answer, or
/// a long text on X11, where foreign characters need several seconds per hundred. Meanwhile nothing else was received,
/// not even the end of the session.
/// <para>
/// Pointer movements that were overtaken by newer ones are left out. Long text is typed in pieces, and when a viewer
/// leaves, what it still has waiting is dropped.
/// </para>
/// </summary>
public sealed class QueuedInput(ISessionChannelHandler input) : ISessionChannelHandler
{
    /// <summary>With more waiting than this, the sender has to wait, as without the queue.</summary>
    internal const int MaxWaiting = 1000;

    /// <summary>Characters typed at once: what is typed between the end of a session and the moment typing stops.</summary>
    internal const int TextPiece = 32;

    /// <summary>How long a departed viewer's keys may take to be released; the desktop may be closed right after that.</summary>
    internal static readonly TimeSpan ReleaseTimeout = TimeSpan.FromSeconds(5);

    private readonly Lock _gate = new();
    private readonly LinkedList<Item> _waiting = new();

    /// <summary>The buttons of each viewer's last pointer event.</summary>
    private readonly Dictionary<string, uint> _buttons = new(StringComparer.Ordinal);
    private bool _running;
    private TaskCompletionSource? _space;
    private Exception? _failure;

    /// <summary>Not carried out yet (for tests).</summary>
    internal int Waiting
    {
        get
        {
            lock (_gate)
            {
                return _waiting.Count;
            }
        }
    }

    public async Task HandleAsync(ISessionContext context, string viewerId, SessionPayload payload, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(context);
        ArgumentNullException.ThrowIfNull(payload);

        if (CustomerQuestions.IsOpen)
        {
            // Decided now and for good: what a supporter does while the customer has to answer must not be carried out later
            // either, when the question is closed. Whatever arrives lets go of the keys that are still held.
            await EnqueueAsync(new Item(viewerId, null, null, CancellationToken.None), cancellationToken).ConfigureAwait(false);
        }
        else if (payload.BodyCase is SessionPayload.BodyOneofCase.PointerEvent or SessionPayload.BodyOneofCase.KeyEvent
            or SessionPayload.BodyOneofCase.SpecialKey)
        {
            foreach (var piece in Pieces(payload))
            {
                await EnqueueAsync(new Item(viewerId, context, piece, cancellationToken), cancellationToken).ConfigureAwait(false);
            }
        }

        ThrowIfFailed();
    }

    public async Task OnViewerReadyAsync(ISessionContext context, string viewerId, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(context);
        await EnqueueAsync(new Item(viewerId, context, null, cancellationToken), cancellationToken).ConfigureAwait(false);
    }

    public void OnViewerGone(string viewerId)
    {
        var gone = new Item(viewerId, null, null, CancellationToken.None);
        lock (_gate)
        {
            for (var node = _waiting.First; node is not null;)
            {
                var next = node.Next;
                if (node.Value.ViewerId == viewerId)
                {
                    _waiting.Remove(node);
                }

                node = next;
            }

            _buttons.Remove(viewerId);
            _waiting.AddFirst(gone); // releases what it holds, before anybody else's input
            MakeSpace();
            Start();
        }

        if (gone.Done.Task.Wait(ReleaseTimeout))
        {
            ThrowIfFailed(); // no further input of this viewer would report it
        }
    }

    /// <summary>Long text in pieces, without tearing surrogate pairs apart; everything else as it is.</summary>
    internal static IEnumerable<SessionPayload> Pieces(SessionPayload payload)
    {
        if (payload is not { BodyCase: SessionPayload.BodyOneofCase.KeyEvent, KeyEvent: { TextMode: true, Key: { Length: > TextPiece and <= InputHandler.MaxTextLength } text } key })
        {
            yield return payload;
            yield break;
        }

        for (var start = 0; start < text.Length;)
        {
            var length = Math.Min(TextPiece, text.Length - start);
            if (start + length < text.Length && char.IsHighSurrogate(text[start + length - 1]))
            {
                length--;
            }

            var piece = key.Clone();
            piece.Key = text.Substring(start, length);
            yield return new SessionPayload { KeyEvent = piece };
            start += length;
        }
    }

    private async Task EnqueueAsync(Item item, CancellationToken cancellationToken)
    {
        while (true)
        {
            Task space;
            lock (_gate)
            {
                if (item.Context is null && _waiting.Last is { Value: { Context: null } release } && release.ViewerId == item.ViewerId)
                {
                    return; // about to be released anyway
                }

                item.OnlyMoves = OnlyMoves(item);
                if (_waiting.Last is { } last && Overtakes(item, last.Value))
                {
                    last.Value = item;
                    return;
                }

                if (_waiting.Count < MaxWaiting)
                {
                    if (item.Context is null)
                    {
                        _buttons.Remove(item.ViewerId);
                    }
                    else if (item.Payload?.PointerEvent is { } pointer)
                    {
                        _buttons[item.ViewerId] = pointer.Buttons;
                    }

                    _waiting.AddLast(item);
                    Start();
                    return;
                }

                space = (_space ??= new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously)).Task;
            }

            await space.WaitAsync(cancellationToken).ConfigureAwait(false);
        }
    }

    /// <summary>
    /// The pointer moves and nothing else: no button is pressed or released here – that has to happen at exactly this
    /// place – and the wheel is not turned. Caller holds the lock.
    /// </summary>
    private bool OnlyMoves(Item item) =>
        item.Payload?.PointerEvent is { WheelX: 0, WheelY: 0 } pointer && pointer.Buttons == _buttons.GetValueOrDefault(item.ViewerId);

    /// <summary>Two movements in a row: the pointer only has to go to the newer place.</summary>
    private static bool Overtakes(Item newer, Item older) =>
        newer.OnlyMoves && older.OnlyMoves && newer.ViewerId == older.ViewerId
        && newer.Payload!.PointerEvent.MonitorId == older.Payload!.PointerEvent.MonitorId;

    /// <summary>Caller holds the lock.</summary>
    private void Start()
    {
        if (!_running)
        {
            _running = true;
            _ = Task.Run(RunAsync);
        }
    }

    /// <summary>Caller holds the lock.</summary>
    private void MakeSpace()
    {
        _space?.TrySetResult();
        _space = null;
    }

    private async Task RunAsync()
    {
        while (true)
        {
            Item item;
            lock (_gate)
            {
                if (_waiting.First is not { } first)
                {
                    _running = false;
                    return;
                }

                item = first.Value;
                _waiting.RemoveFirst();
                MakeSpace();
            }

            try
            {
                await CarryOutAsync(item).ConfigureAwait(false);
            }
            catch (OperationCanceledException)
            {
                // the connection ended
            }
            catch (Exception ex)
            {
                Volatile.Write(ref _failure, ex); // for the next caller, who logs it; the next input is tried again
            }
            finally
            {
                item.Done.TrySetResult();
            }
        }
    }

    private Task CarryOutAsync(Item item)
    {
        if (item.Context is not { } context)
        {
            input.OnViewerGone(item.ViewerId);
            return Task.CompletedTask;
        }

        return item.Payload is { } payload
            ? input.HandleAsync(context, item.ViewerId, payload, item.CancellationToken)
            : input.OnViewerReadyAsync(context, item.ViewerId, item.CancellationToken);
    }

    private void ThrowIfFailed()
    {
        if (Interlocked.Exchange(ref _failure, null) is { } failure)
        {
            ExceptionDispatchInfo.Throw(failure);
        }
    }

    /// <summary>No context: everything the viewer holds is released (it left, or a question to the customer is open). No payload: it is ready.</summary>
    private sealed record Item(string ViewerId, ISessionContext? Context, SessionPayload? Payload, CancellationToken CancellationToken)
    {
        public bool OnlyMoves { get; set; }

        public TaskCompletionSource Done { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
    }
}
