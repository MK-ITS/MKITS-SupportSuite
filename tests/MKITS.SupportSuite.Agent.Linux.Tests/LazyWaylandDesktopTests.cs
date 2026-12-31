// SPDX-License-Identifier: AGPL-3.0-only
// Copyright (C) MK-ITSolutions and contributors

using MKITS.SupportSuite.Agent.Core.Features;
using MKITS.SupportSuite.Agent.Linux.Platform;
using MKITS.SupportSuite.Agent.Linux.Wayland;
using MKITS.SupportSuite.Common.Protocol.V0;

namespace MKITS.SupportSuite.Agent.Linux.Tests;

/// <summary>When the installed agent opens the Wayland desktop, and when it does not ask the user again.</summary>
public sealed class LazyWaylandDesktopTests
{
    [Fact]
    public async Task GetMonitors_WhileTheUserStillChooses_DoesNotWait()
    {
        // It waited up to a minute, and with it everything else the service sent to the window: the supporter's chat message
        // "please choose your screen" arrived only after the user had done so.
        var chosen = new TaskCompletionSource<ISharedDesktop>(TaskCreationOptions.RunContinuationsAsynchronously);
        await using var desktop = new LazyWaylandDesktop(_ => chosen.Task);
        desktop.Start();

        var asking = Task.Run(() => desktop.GetMonitors());
        Assert.Empty(await asking.WaitAsync(TimeSpan.FromSeconds(10)));

        chosen.SetResult(new FakeDesktop());
        await Eventually(() => desktop.GetMonitors().Count == 1);
    }

    [Fact]
    public async Task LostDesktop_IsOpenedAgainForTheNextSupporter()
    {
        var opened = new List<FakeDesktop>();
        await using var desktop = Create(opened);
        desktop.Start();
        await Eventually(() => desktop.GetMonitors().Count == 1);
        desktop.Start(); // open already
        Assert.Single(opened);

        opened[0].Stopped = true;
        desktop.Start();

        await Eventually(() => opened.Count == 2 && desktop.GetMonitors().Count == 1);
        Assert.True(opened[0].Disposed);
    }

    [Fact]
    public async Task UserStoppedSharing_IsNotAskedAgain()
    {
        var opened = new List<FakeDesktop>();
        await using var desktop = Create(opened);
        desktop.Start();
        await Eventually(() => desktop.GetMonitors().Count == 1);

        opened[0].StoppedByUser = true;
        opened[0].Stopped = true;
        desktop.Start();
        desktop.Start();

        await Task.Delay(100);
        Assert.Single(opened);
    }

    [Theory]
    [InlineData(1u, 1)] // the user said no
    [InlineData(2u, 2)] // the portal failed
    public async Task RefusedDesktop_IsAskedForAgain_OnlyAfterAFailure(uint response, int expected)
    {
        var asked = 0;
        await using var desktop = new LazyWaylandDesktop(_ =>
        {
            Interlocked.Increment(ref asked);
            return Task.FromException<ISharedDesktop>(
                new DesktopUnavailableException("PORTAL_DECLINED", "refused", new PortalRequestException("Start", response)));
        });
        desktop.Start();
        await Eventually(() => Volatile.Read(ref asked) == 1);

        // The first attempt may still be finishing: several supporters' worth of tries.
        for (var i = 0; i < 20 && Volatile.Read(ref asked) < 2; i++)
        {
            await Task.Delay(20);
            desktop.Start();
        }

        await Task.Delay(50);
        Assert.Equal(expected, Math.Min(2, Volatile.Read(ref asked)));
    }

    private static LazyWaylandDesktop Create(List<FakeDesktop> opened) => new(_ =>
    {
        var desktop = new FakeDesktop();
        opened.Add(desktop);
        return Task.FromResult<ISharedDesktop>(desktop);
    });

    private static async Task Eventually(Func<bool> condition)
    {
        for (var i = 0; i < 500 && !condition(); i++)
        {
            await Task.Delay(20);
        }

        Assert.True(condition(), "condition not reached in time");
    }

    private sealed class FakeDesktop : ISharedDesktop, IScreenSource, IInputInjector
    {
        private volatile bool _stopped;
        private volatile bool _stoppedByUser;
        private volatile bool _disposed;

        public bool Stopped
        {
            get => _stopped;
            set => _stopped = value;
        }

        public bool StoppedByUser
        {
            get => _stoppedByUser;
            set => _stoppedByUser = value;
        }

        public bool Disposed => _disposed;

        public IScreenSource Screen => this;

        public IInputInjector Input => this;

        public IReadOnlyList<MonitorDescriptor> GetMonitors() => Stopped ? [] : [new MonitorDescriptor(1, "1", 0, 0, 800, 600, Primary: true)];

        public EncodedFrame? Capture(uint monitorId, int quality, CancellationToken cancellationToken) => null;

        public void MovePointer(int x, int y)
        {
        }

        public void SetButton(PointerButtons button, bool down)
        {
        }

        public void Wheel(int deltaX, int deltaY)
        {
        }

        public void Key(string code, bool down)
        {
        }

        public void Text(string text)
        {
        }

        public void Special(SpecialKeyKind kind)
        {
        }

        public ValueTask DisposeAsync()
        {
            _disposed = true;
            return ValueTask.CompletedTask;
        }
    }
}
