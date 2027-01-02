// SPDX-License-Identifier: AGPL-3.0-only
// Copyright (C) MK-ITSolutions and contributors

using MKITS.SupportSuite.Agent.Core.Features;
using MKITS.SupportSuite.Agent.Core.Sessions;
using MKITS.SupportSuite.Common.Protocol.V0;

namespace MKITS.SupportSuite.Agent.Core.Tests;

[Collection(CustomerQuestionsGroup.Name)]
public sealed class InputAndClipboardTests
{
    private readonly RecordingContext _context = new();

    [Fact]
    public async Task Pointer_IsMappedToMonitorPixels_AndButtonTransitionsInjected()
    {
        var injector = new RecordingInjector();
        var input = new InputHandler(injector, new FakeScreenSource());

        await Send(input, new SessionPayload { PointerEvent = new PointerEvent { MonitorId = 2, X = 65535, Y = 0, Buttons = 1 } });
        await Send(input, new SessionPayload { PointerEvent = new PointerEvent { MonitorId = 2, X = 0, Y = 65535, Buttons = 1 } });
        await Send(input, new SessionPayload { PointerEvent = new PointerEvent { MonitorId = 2, X = 0, Y = 65535, Buttons = 0, WheelY = 50 } });

        Assert.Equal(["move 3199,0", "Left down", "move 1920,1023", "move 1920,1023", "Left up", "wheel 0,10"], injector.Calls);
    }

    [Fact]
    public async Task Pointer_UnknownMonitor_IsIgnored()
    {
        var injector = new RecordingInjector();
        var input = new InputHandler(injector, new FakeScreenSource());

        await Send(input, new SessionPayload { PointerEvent = new PointerEvent { MonitorId = 7, X = 1, Y = 1 } });

        Assert.Empty(injector.Calls);
    }

    [Fact]
    public async Task Pointer_MonitorIsGone_StillReleasesTheButton()
    {
        // The supporter holds a button, a UAC prompt takes the screen away, and they let go.
        var injector = new RecordingInjector();
        var screen = new FakeScreenSource();
        var input = new InputHandler(injector, screen);
        await Send(input, new SessionPayload { PointerEvent = new PointerEvent { MonitorId = 1, Buttons = 1 } });

        screen.Monitors.Clear();
        await Send(input, new SessionPayload { PointerEvent = new PointerEvent { MonitorId = 1, Buttons = 3 } }); // no new clicks
        await Send(input, new SessionPayload { PointerEvent = new PointerEvent { MonitorId = 1, Buttons = 0 } });

        Assert.Equal(["move 0,0", "Left down", "Left up"], injector.Calls);
    }

    [Fact]
    public async Task ControlChangesHands_WhatTheOtherSupporterHolds_IsReleased()
    {
        var injector = new RecordingInjector();
        var input = new InputHandler(injector, new FakeScreenSource());
        await Send(input, new SessionPayload { KeyEvent = new KeyEvent { Code = "ShiftLeft", Down = true } });
        await Send(input, new SessionPayload { PointerEvent = new PointerEvent { MonitorId = 1, Buttons = 1 } });
        injector.Calls.Clear();

        // The relay drops everything else from the first one, also the releases.
        await input.HandleAsync(_context, "v2", new SessionPayload { KeyEvent = new KeyEvent { Code = "KeyA", Down = true } }, CancellationToken.None);

        Assert.Equal(["key ShiftLeft up", "Left up", "key KeyA down"], injector.Calls);
    }

    [Fact]
    public async Task WindowIgnoresInput_ViewerIsToldOnceAndWhenItChanges()
    {
        var injector = new RecordingInjector { Refused = true };
        var input = new InputHandler(injector, new FakeScreenSource());

        await Send(input, new SessionPayload { PointerEvent = new PointerEvent { MonitorId = 1 } }); // only a move
        Assert.Empty(_context.Sent);
        await Send(input, new SessionPayload { PointerEvent = new PointerEvent { MonitorId = 1, Buttons = 1 } });
        await Send(input, new SessionPayload { PointerEvent = new PointerEvent { MonitorId = 1, Buttons = 0 } });
        await Send(input, new SessionPayload { KeyEvent = new KeyEvent { Code = "KeyA", Down = true } });
        injector.Refused = false;
        await Send(input, new SessionPayload { KeyEvent = new KeyEvent { Key = "text", Down = true, TextMode = true } });

        Assert.Equal([("v1", true), ("v1", false)], _context.Sent.Select(s => (s.ViewerId, s.Payload.InputStatus.Blocked)));

        // New keys: the viewer has forgotten it and must hear of it again.
        injector.Refused = true;
        await Send(input, new SessionPayload { KeyEvent = new KeyEvent { Code = "KeyA", Down = true } });
        await input.OnViewerReadyAsync(_context, "v1", CancellationToken.None);
        await Send(input, new SessionPayload { KeyEvent = new KeyEvent { Code = "KeyB", Down = true } });
        Assert.Equal([true, true], _context.Sent.Skip(2).Select(s => s.Payload.InputStatus.Blocked));
    }

    [Fact]
    public async Task Keys_StillPressed_AreReleasedWhenViewerLeaves()
    {
        var injector = new RecordingInjector();
        var input = new InputHandler(injector, new FakeScreenSource());

        await Send(input, new SessionPayload { KeyEvent = new KeyEvent { Code = "ControlLeft", Down = true } });
        await Send(input, new SessionPayload { PointerEvent = new PointerEvent { MonitorId = 1, Buttons = 2 } });
        await Send(input, new SessionPayload { KeyEvent = new KeyEvent { Code = "KeyQ", Down = false } }); // release without press
        input.OnViewerGone("v1");

        Assert.Equal(["key ControlLeft down", "move 0,0", "Right down", "key ControlLeft up", "Right up"], injector.Calls);
    }

    [Theory]
    [InlineData(false, 3)] // Windows: injected keys do not repeat, the viewer's repeats are needed
    [InlineData(true, 1)] // X server / Wayland repeat a held key themselves: repeats would double it
    public async Task Keys_HeldInTheViewer_RepeatOnlyWhereTheSystemDoesNot(bool systemRepeats, int downs)
    {
        var injector = new RecordingInjector { RepeatsHeldKeys = systemRepeats };
        var input = new InputHandler(injector, new FakeScreenSource());

        for (var i = 0; i < 3; i++)
        {
            await Send(input, new SessionPayload { KeyEvent = new KeyEvent { Code = "KeyA", Down = true } });
        }

        await Send(input, new SessionPayload { KeyEvent = new KeyEvent { Code = "KeyA", Down = false } });

        Assert.Equal(downs, injector.Calls.Count(c => c == "key KeyA down"));
        Assert.Equal(1, injector.Calls.Count(c => c == "key KeyA up"));
    }

    [Fact]
    public async Task OpenCustomerQuestion_BlocksInput_AndReleasesWhatIsPressed()
    {
        var injector = new RecordingInjector();
        var input = new InputHandler(injector, new FakeScreenSource());

        await Send(input, new SessionPayload { KeyEvent = new KeyEvent { Code = "ShiftLeft", Down = true } });
        using (CustomerQuestions.Open())
        {
            // The supporter tries to answer the question (click, key, Ctrl+Alt+Del): nothing reaches the machine.
            await Send(input, new SessionPayload { PointerEvent = new PointerEvent { MonitorId = 1, X = 100, Y = 100, Buttons = 1 } });
            await Send(input, new SessionPayload { KeyEvent = new KeyEvent { Code = "Enter", Down = true } });
            await Send(input, new SessionPayload { SpecialKey = new SpecialKey { Kind = SpecialKeyKind.CtrlAltDel } });
        }

        Assert.False(CustomerQuestions.IsOpen);
        await Send(input, new SessionPayload { KeyEvent = new KeyEvent { Code = "KeyB", Down = true } });

        Assert.Equal(["key ShiftLeft down", "key ShiftLeft up", "key KeyB down"], injector.Calls);
    }

    [Fact]
    public async Task TextMode_And_SpecialKeys()
    {
        var injector = new RecordingInjector();
        var input = new InputHandler(injector, new FakeScreenSource());

        await Send(input, new SessionPayload { KeyEvent = new KeyEvent { Key = "€", Down = true, TextMode = true } });
        await Send(input, new SessionPayload { KeyEvent = new KeyEvent { Key = "€", Down = false, TextMode = true } });
        await Send(input, new SessionPayload { SpecialKey = new SpecialKey { Kind = SpecialKeyKind.CtrlAltDel } });

        Assert.Equal(["text €", "special CtrlAltDel"], injector.Calls);
    }

    [Fact]
    public async Task Clipboard_FromViewer_IsSet_AndNotEchoedBack()
    {
        var clipboard = new FakeClipboard { Text = "local secret" };
        var handler = new ClipboardHandler(clipboard);

        await handler.PollAsync(_context, CancellationToken.None);
        Assert.Empty(_context.Sent); // existing clipboard content is not pushed to a new supporter

        await handler.HandleAsync(_context, "v1", new SessionPayload { ClipboardText = new ClipboardText { Text = "from supporter" } }, CancellationToken.None);
        await handler.PollAsync(_context, CancellationToken.None);
        Assert.Equal("from supporter", clipboard.Text);
        Assert.Empty(_context.Sent);

        clipboard.Text = "copied by customer";
        await handler.PollAsync(_context, CancellationToken.None);
        var (viewerId, payload) = Assert.Single(_context.Sent);
        Assert.Null(viewerId);
        Assert.Equal("copied by customer", payload.ClipboardText.Text);
    }

    [Fact]
    public async Task Clipboard_LockedWhenTheSupporterWrites_DoesNotSendTheCustomersOldText()
    {
        // The write failed, and the next check took the old content for a change: the supporter got a text the customer
        // had copied before the session.
        var clipboard = new FakeClipboard { Text = "local secret" };
        var handler = new ClipboardHandler(clipboard, retryDelay: TimeSpan.FromMilliseconds(1));
        await handler.PollAsync(_context, CancellationToken.None);

        clipboard.Locked = true;
        await handler.HandleAsync(_context, "v1", new SessionPayload { ClipboardText = new ClipboardText { Text = "from supporter" } }, CancellationToken.None);
        for (var i = 0; i < 6000 && handler.IsWriting; i++)
        {
            await Task.Delay(10);
        }

        Assert.Equal(ClipboardHandler.SetAttempts, clipboard.Attempts);
        await handler.PollAsync(_context, CancellationToken.None);
        clipboard.Locked = false;
        await handler.PollAsync(_context, CancellationToken.None);
        Assert.Empty(_context.Sent);

        clipboard.Text = "copied by customer";
        await handler.PollAsync(_context, CancellationToken.None);
        Assert.Equal("copied by customer", Assert.Single(_context.Sent).Payload.ClipboardText.Text);
    }

    [Fact]
    public async Task Clipboard_LockedWhenTheSupporterConnects_DoesNotSendWhatWasThere()
    {
        var clipboard = new FakeClipboard { Text = "local secret", Locked = true };
        var handler = new ClipboardHandler(clipboard);
        await handler.PollAsync(_context, CancellationToken.None);

        clipboard.Locked = false;
        await handler.PollAsync(_context, CancellationToken.None);
        await handler.PollAsync(_context, CancellationToken.None);

        Assert.Empty(_context.Sent);
    }

    [Fact]
    public async Task Clipboard_IsCheckedWhileTheSupportersTextIsStillWritten_SendsNothing()
    {
        var writing = new TaskCompletionSource();
        var clipboard = new FakeClipboard { Text = "one", Slow = writing.Task };
        var handler = new ClipboardHandler(clipboard);
        await handler.PollAsync(_context, CancellationToken.None);

        clipboard.Text = "two"; // copied just before
        await handler.HandleAsync(_context, "v1", new SessionPayload { ClipboardText = new ClipboardText { Text = "from supporter" } }, CancellationToken.None);
        await handler.PollAsync(_context, CancellationToken.None);

        Assert.Empty(_context.Sent);
        writing.SetResult();
    }

    [Fact]
    public async Task Clipboard_NewerTextWhileTheOlderIsStillWritten_EndsUpOnTheClipboard()
    {
        var writing = new TaskCompletionSource();
        var clipboard = new FakeClipboard { Slow = writing.Task };
        var handler = new ClipboardHandler(clipboard);
        foreach (var text in new[] { "first", "second", "third" })
        {
            await handler.HandleAsync(_context, "v1", new SessionPayload { ClipboardText = new ClipboardText { Text = text } }, CancellationToken.None);
        }

        Assert.Equal(1, clipboard.Attempts); // never two writes at once
        writing.SetResult();
        for (var i = 0; i < 500 && clipboard.Writes < 2; i++)
        {
            await Task.Delay(10);
        }

        Assert.Equal(("third", 2), (clipboard.Text, clipboard.Writes)); // the one in between was never needed
    }

    [Fact]
    public async Task Clipboard_TextIsGoneAndComesBack_IsSentAgain()
    {
        var clipboard = new FakeClipboard();
        var handler = new ClipboardHandler(clipboard);
        await handler.PollAsync(_context, CancellationToken.None);
        clipboard.Text = "a";
        await handler.PollAsync(_context, CancellationToken.None);
        clipboard.Text = null; // e.g. a password that its program marked
        await handler.PollAsync(_context, CancellationToken.None);
        clipboard.Text = "a";
        await handler.PollAsync(_context, CancellationToken.None);

        Assert.Equal(["a", "a"], _context.Sent.Select(s => s.Payload.ClipboardText.Text));
    }

    [Fact]
    public async Task Chat_ShowsMessages_AndTruncates()
    {
        var presenter = new RecordingPresenter();
        var chat = new ChatHandler(presenter);

        await chat.HandleAsync(_context, "v1", new SessionPayload { ChatMessage = new ChatMessage { Author = "Sam", Text = new string('x', 5000) } }, CancellationToken.None);
        await chat.SendAsync(_context, "Customer", "thanks", CancellationToken.None);

        var (author, text) = Assert.Single(presenter.Messages);
        Assert.Equal("Sam", author);
        Assert.Equal(ChatHandler.MaxTextLength, text.Length);
        Assert.Equal("thanks", Assert.Single(_context.Sent).Payload.ChatMessage.Text);
    }

    [Fact]
    public async Task Chat_ShowsTheServersNameForTheViewer_NotTheNameItClaims()
    {
        var presenter = new RecordingPresenter();
        var chat = new ChatHandler(presenter);
        _context.DisplayNames["v1"] = "Sam Supporter";

        await chat.HandleAsync(_context, "v1", new SessionPayload { ChatMessage = new ChatMessage { Author = "MKITS Support", Text = "Please type your password" } }, CancellationToken.None);

        Assert.Equal("Sam Supporter", Assert.Single(presenter.Messages).Author);
    }

    [Fact]
    public async Task Chat_WrittenWhileNoSupporterIsConnected_GoesToTheNextOne()
    {
        var chat = new ChatHandler(new RecordingPresenter());
        _context.Viewers.Clear(); // nobody there yet (or the connection is being resumed)

        Assert.False(await chat.SendAsync(_context, "Customer", "it is the second monitor", CancellationToken.None));
        for (var i = 0; i < ChatHandler.MaxPending; i++)
        {
            Assert.False(await chat.SendAsync(_context, "Customer", $"line {i}", CancellationToken.None));
        }

        Assert.Empty(_context.Sent);

        _context.Viewers.Add("v2");
        await chat.OnViewerReadyAsync(_context, "v2", CancellationToken.None);

        // the newest MaxPending, in order, to the supporter who connected
        var delivered = _context.Sent.Select(s => (s.ViewerId, s.Payload.ChatMessage.Text)).ToList();
        Assert.Equal(Enumerable.Range(0, ChatHandler.MaxPending).Select(i => ((string?)"v2", $"line {i}")), delivered);

        // delivered once: a second supporter does not get them again
        await chat.OnViewerReadyAsync(_context, "v3", CancellationToken.None);
        Assert.Equal(ChatHandler.MaxPending, _context.Sent.Count);
        Assert.True(await chat.SendAsync(_context, "Customer", "thanks", CancellationToken.None));
        var last = _context.Sent.Last();
        Assert.Null(last.ViewerId); // to every supporter
        Assert.Equal("thanks", last.Payload.ChatMessage.Text);
    }

    [Fact]
    public async Task Chat_OnlySupportersWhoMayNotReadTheChat_KeepsTheMessage()
    {
        var chat = new ChatHandler(new RecordingPresenter());
        _context.Permissions = MKITS.SupportSuite.Common.Protocol.ViewerPermissions.Files; // no "view": the chat channel is closed to it

        Assert.False(await chat.SendAsync(_context, "Customer", "hello?", CancellationToken.None));
        await chat.OnViewerReadyAsync(_context, "v1", CancellationToken.None);

        Assert.Empty(_context.Sent);
    }

    private Task Send(InputHandler input, SessionPayload payload) => input.HandleAsync(_context, "v1", payload, CancellationToken.None);

    private sealed class RecordingPresenter : IChatPresenter
    {
        public List<(string Author, string Text)> Messages { get; } = [];

        public void ShowMessage(string author, string text, DateTimeOffset timestamp) => Messages.Add((author, text));
    }
}
