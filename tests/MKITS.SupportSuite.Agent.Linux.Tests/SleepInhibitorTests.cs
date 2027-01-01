// SPDX-License-Identifier: AGPL-3.0-only
// Copyright (C) MK-ITSolutions and contributors

using System.Collections.Concurrent;
using MKITS.SupportSuite.Agent.Linux.Platform;
using Tmds.DBus.Protocol;

namespace MKITS.SupportSuite.Agent.Linux.Tests;

/// <summary><see cref="SleepInhibitor"/> against fake desktop services on a private bus.</summary>
public sealed class SleepInhibitorTests(PipeWireFixture bus) : IClassFixture<PipeWireFixture>, IAsyncLifetime, IDisposable
{
    private static readonly TimeSpan Timeout = TimeSpan.FromSeconds(10);

    private Connection? _desktop;
    private FakeInhibit? _screenSaver;
    private FakeInhibit? _login;

    public async Task InitializeAsync()
    {
        Assert.True(bus.BusReady, "dbus-daemon is needed");
        _desktop = new Connection(bus.BusAddress);
        await _desktop.ConnectAsync();
        _screenSaver = new FakeInhibit(SleepInhibitor.ScreenSaver.Path, 2);
        _login = new FakeInhibit(SleepInhibitor.Login.Path, 4);
        _desktop.AddMethodHandler(_screenSaver);
        _desktop.AddMethodHandler(_login);
    }

    public Task DisposeAsync() => Task.CompletedTask;

    public void Dispose() => _desktop?.Dispose();

    [Fact]
    public async Task Desktop_IsAsked_AndTheRequestEndsWithTheConnection()
    {
        var target = SleepInhibitor.ScreenSaver with { Service = _desktop!.UniqueName! };

        var hold = await SleepInhibitor.HoldAsync(bus.BusAddress, [target], SleepInhibitor.AskDesktopAsync).WaitAsync(Timeout);

        Assert.NotNull(hold);
        var (sender, arguments) = Assert.Single(_screenSaver!.Requests);
        Assert.Equal("MKITS SupportSuite|A supporter is connected", arguments);
        Assert.True(await IsConnectedAsync(sender));
        hold.Dispose();
        for (var i = 0; i < 100 && await IsConnectedAsync(sender); i++)
        {
            await Task.Delay(50);
        }

        Assert.False(await IsConnectedAsync(sender)); // the desktop drops the requests of a client that is gone
    }

    [Fact]
    public async Task Login_GetsTheIdleLock()
    {
        var target = SleepInhibitor.Login with { Service = _desktop!.UniqueName! };

        using var hold = await SleepInhibitor.HoldAsync(bus.BusAddress, [target], SleepInhibitor.AskLoginAsync).WaitAsync(Timeout);

        Assert.NotNull(hold);
        Assert.Equal("idle|MKITS SupportSuite|A supporter is connected|block", Assert.Single(_login!.Requests).Arguments);
    }

    [Fact]
    public async Task Login_AskedRightAfterConnecting_NeverLosesTheDescriptor()
    {
        // The bus announces the connection's name at that moment: read together with the answer, its descriptor was lost.
        var target = SleepInhibitor.Login with { Service = _desktop!.UniqueName! };

        for (var i = 0; i < 200; i++)
        {
            using var hold = await SleepInhibitor.HoldAsync(bus.BusAddress, [target], SleepInhibitor.AskLoginAsync).WaitAsync(Timeout);
            Assert.NotNull(hold);
        }
    }

    [Fact]
    public async Task FirstServiceIsMissing_AsksTheNextOne()
    {
        var target = SleepInhibitor.ScreenSaver with { Service = _desktop!.UniqueName! };

        using var hold = await SleepInhibitor.HoldAsync(bus.BusAddress, [SleepInhibitor.PowerManagement, target], SleepInhibitor.AskDesktopAsync).WaitAsync(Timeout);

        Assert.NotNull(hold);
        Assert.Single(_screenSaver!.Requests);
    }

    [Fact]
    public async Task NoService_OrNoBus_IsNull()
    {
        Assert.Null(await SleepInhibitor.HoldAsync(bus.BusAddress, [SleepInhibitor.ScreenSaver, SleepInhibitor.PowerManagement], SleepInhibitor.AskDesktopAsync).WaitAsync(Timeout));
        Assert.Null(await SleepInhibitor.HoldAsync(null, [SleepInhibitor.ScreenSaver], SleepInhibitor.AskDesktopAsync));
    }

    private async Task<bool> IsConnectedAsync(string name)
    {
        MessageBuffer message;
        using (var writer = _desktop!.GetMessageWriter())
        {
            writer.WriteMethodCallHeader("org.freedesktop.DBus", "/org/freedesktop/DBus", "org.freedesktop.DBus", "NameHasOwner", "s");
            writer.WriteString(name);
            message = writer.CreateMessage();
        }

        return await _desktop.CallMethodAsync(message, static (Message reply, object? _) => reply.GetBodyReader().ReadBool()).WaitAsync(Timeout);
    }

    /// <summary>Two arguments: answers with a cookie as a desktop does; four: with a descriptor as systemd-logind.</summary>
    private sealed class FakeInhibit(string path, int argumentCount) : IMethodHandler
    {
        public string Path => path;

        public ConcurrentQueue<(string Sender, string Arguments)> Requests { get; } = new();

        public bool RunMethodHandlerSynchronously(Message message) => true;

        public ValueTask HandleMethodAsync(MethodContext context)
        {
            var reader = context.Request.GetBodyReader();
            var arguments = new List<string>();
            for (var i = 0; i < argumentCount; i++)
            {
                arguments.Add(reader.ReadString());
            }

            Requests.Enqueue((context.Request.SenderAsString!, string.Join('|', arguments)));
            if (argumentCount == 2)
            {
                using var writer = context.CreateReplyWriter("u");
                writer.WriteUInt32(7);
                context.Reply(writer.CreateMessage());
            }
            else
            {
                using var file = File.OpenHandle("/dev/null");
                using var writer = context.CreateReplyWriter("h");
                writer.WriteHandle(file);
                context.Reply(writer.CreateMessage());
            }

            return ValueTask.CompletedTask;
        }
    }
}
