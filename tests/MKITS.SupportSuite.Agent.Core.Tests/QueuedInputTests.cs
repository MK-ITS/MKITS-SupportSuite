// SPDX-License-Identifier: AGPL-3.0-only
// Copyright (C) MK-ITSolutions and contributors

using System.Collections.Concurrent;
using MKITS.SupportSuite.Agent.Core.Features;
using MKITS.SupportSuite.Agent.Core.Sessions;
using MKITS.SupportSuite.Common.Protocol.V0;

namespace MKITS.SupportSuite.Agent.Core.Tests;

[Collection(CustomerQuestionsGroup.Name)]
public sealed class QueuedInputTests
{
    private static readonly TimeSpan Timeout = TimeSpan.FromSeconds(60);

    private readonly SlowInput _slow = new();
    private readonly QueuedInput _input;
    private readonly NoContext _context = new();

    public QueuedInputTests() => _input = new QueuedInput(_slow);

    [Fact]
    public async Task Input_ThatTakesLong_DoesNotHoldUpTheCaller_AndOvertakenMovementsAreLeftOut()
    {
        await SendAsync("v1", Move(1));
        await _slow.Entered.WaitAsync(Timeout);

        // All of this returns while the first movement is still being carried out.
        for (uint x = 2; x <= 50; x++)
        {
            await SendAsync("v1", Move(x));
        }

        await SendAsync("v1", Move(50, buttons: 1));
        await SendAsync("v1", Move(60, buttons: 1));
        await SendAsync("v1", Move(70, buttons: 1));
        await SendAsync("v1", Move(70));
        _slow.Release();
        await DoneAsync(5);

        Assert.Equal(["move 1/0", "move 50/0", "move 50/1", "move 70/1", "move 70/0"], _slow.Done);
    }

    [Fact]
    public async Task Viewer_WhoLeaves_StopsTypingAndReleasesAtOnce_AndOthersGoOn()
    {
        await SendAsync("v1", Text(new string('x', 4096)));
        await _slow.Entered.WaitAsync(Timeout);
        await SendAsync("v2", Text("other"));

        var gone = Task.Run(() => _input.OnViewerGone("v1"));
        for (var i = 0; i < 6000 && _input.Waiting != 2; i++) // the departure and the other viewer's text
        {
            await Task.Delay(10);
        }

        Assert.False(gone.IsCompleted); // the keys are released when it returns: the desktop may be closed then
        _slow.Release();
        await gone.WaitAsync(Timeout);
        await DoneAsync(3);

        Assert.Equal(["text " + new string('x', QueuedInput.TextPiece), "gone v1", "text other"], _slow.Done);
    }

    [Fact]
    public async Task Input_DuringAQuestionToTheCustomer_IsNotCarriedOutLaterEither()
    {
        await SendAsync("v1", Text("before"));
        await _slow.Entered.WaitAsync(Timeout);
        using (CustomerQuestions.Open())
        {
            await SendAsync("v1", Text("yes"));
            await SendAsync("v1", Move(5, buttons: 1));
            await SendAsync("v1", new SessionPayload { FrameAck = new FrameAck { FrameSequence = 1 } });
        }

        await SendAsync("v1", Text("after"));
        _slow.Release(); // the input was busy until after the question
        await DoneAsync(3);

        Assert.Equal(["text before", "gone v1", "text after"], _slow.Done); // only what is held is let go
    }

    [Fact]
    public void Pieces_KeepTheTextAndItsSurrogatePairs()
    {
        var text = new string('a', QueuedInput.TextPiece - 1) + string.Concat(Enumerable.Repeat("😀", 40)) + "ä";

        var pieces = QueuedInput.Pieces(Text(text)).Select(p => p.KeyEvent).ToList();

        Assert.Equal(text, string.Concat(pieces.Select(p => p.Key)));
        Assert.All(pieces, p => Assert.True(p is { TextMode: true, Down: true } && p.Key.Length <= QueuedInput.TextPiece));
        Assert.All(pieces, p => Assert.False(char.IsLowSurrogate(p.Key[0]) || char.IsHighSurrogate(p.Key[^1])));
        Assert.Single(QueuedInput.Pieces(Text("short")));
        Assert.Single(QueuedInput.Pieces(Text(new string('x', 5000)))); // refused as a whole by InputHandler
    }

    [Fact]
    public async Task TooMuchWaiting_MakesTheSenderWait_InsteadOfFillingTheMemory()
    {
        await SendAsync("v1", Text("first"));
        await _slow.Entered.WaitAsync(Timeout);
        for (var i = 0; i < QueuedInput.MaxWaiting; i++)
        {
            await SendAsync("v1", Text("x"));
        }

        var oneMore = SendAsync("v1", Text("last"));
        Assert.False(oneMore.IsCompleted);
        _slow.Release();
        await oneMore.WaitAsync(Timeout);
        await DoneAsync(QueuedInput.MaxWaiting + 2);

        Assert.Equal("text last", _slow.Done.Last());
    }

    [Fact]
    public async Task Failure_IsReportedWithTheNextInput_WhichIsStillCarriedOut()
    {
        _slow.Release();
        await SendAsync("v1", Text("fail"));
        await _slow.Failed.WaitAsync(Timeout);

        var error = await Assert.ThrowsAsync<InvalidOperationException>(async () =>
        {
            for (var i = 0; i < 500; i++) // the failure is noted just after it happened
            {
                await SendAsync("v1", Text("next"));
                await Task.Delay(10);
            }
        });

        Assert.Equal("broken", error.Message); // logged by the caller (ChannelHandlers)
        await DoneAsync(1);
    }

    [Fact]
    public void FailedRelease_IsReportedAtOnce()
    {
        var input = new QueuedInput(new BrokenRelease());

        // On an overloaded machine the first call may give up waiting; the failure is reported with the next one then.
        var error = Enumerable.Range(0, 12).Select(_ => Record.Exception(() => input.OnViewerGone("v1"))).First(e => e is not null);

        Assert.Equal("stuck", error!.Message);
    }

    private sealed class BrokenRelease : ISessionChannelHandler
    {
        public Task HandleAsync(ISessionContext context, string viewerId, SessionPayload payload, CancellationToken cancellationToken) => Task.CompletedTask;

        public void OnViewerGone(string viewerId) => throw new InvalidOperationException("stuck");
    }

    [Fact]
    public async Task OtherPayloads_AreNotQueued()
    {
        _slow.Release();
        await SendAsync("v1", new SessionPayload { FrameAck = new FrameAck { FrameSequence = 1 } });
        await SendAsync("v1", Text("x"));
        await DoneAsync(1);

        Assert.Equal(["text x"], _slow.Done);
    }

    private Task SendAsync(string viewerId, SessionPayload payload) => _input.HandleAsync(_context, viewerId, payload, CancellationToken.None);

    private async Task DoneAsync(int count)
    {
        for (var i = 0; i < 6000 && _slow.Done.Count < count; i++)
        {
            await Task.Delay(10);
        }

        Assert.True(_slow.Done.Count >= count, $"{_slow.Done.Count} of {count}");
    }

    private static SessionPayload Move(uint x, uint buttons = 0) => new() { PointerEvent = new PointerEvent { MonitorId = 1, X = x, Buttons = buttons } };

    private static SessionPayload Text(string text) => new() { KeyEvent = new KeyEvent { TextMode = true, Down = true, Key = text } };

    /// <summary>Hangs with the first input until it is released.</summary>
    private sealed class SlowInput : ISessionChannelHandler
    {
        private readonly TaskCompletionSource _entered = new(TaskCreationOptions.RunContinuationsAsynchronously);
        private readonly TaskCompletionSource _released = new(TaskCreationOptions.RunContinuationsAsynchronously);
        private readonly TaskCompletionSource _failed = new(TaskCreationOptions.RunContinuationsAsynchronously);

        public Task Entered => _entered.Task;

        public Task Failed => _failed.Task;

        public ConcurrentQueue<string> Done { get; } = new();

        public void Release() => _released.TrySetResult();

        public async Task HandleAsync(ISessionContext context, string viewerId, SessionPayload payload, CancellationToken cancellationToken)
        {
            _entered.TrySetResult();
            await _released.Task;
            if (payload.KeyEvent?.Key == "fail")
            {
                _failed.TrySetResult();
                throw new InvalidOperationException("broken");
            }

            Done.Enqueue(payload.PointerEvent is { } pointer ? $"move {pointer.X}/{pointer.Buttons}" : $"text {payload.KeyEvent?.Key}");
        }

        public void OnViewerGone(string viewerId) => Done.Enqueue($"gone {viewerId}");
    }

    private sealed class NoContext : ISessionContext
    {
        public IReadOnlyCollection<string> ReadyViewerIds => [];

        public Task SendAsync(string? viewerId, SessionPayload payload, CancellationToken cancellationToken) => Task.CompletedTask;
    }
}
