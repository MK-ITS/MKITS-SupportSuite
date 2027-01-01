// SPDX-License-Identifier: AGPL-3.0-only
// Copyright (C) MK-ITSolutions and contributors

using System.IO.Pipes;
using MKITS.SupportSuite.Agent.Core.Features;
using MKITS.SupportSuite.Agent.Windows.Elevation;
using MKITS.SupportSuite.Agent.Windows.Permanent;
using MKITS.SupportSuite.Common.Protocol.V0;

namespace MKITS.SupportSuite.Agent.Windows.Tests;

/// <summary>The service's helper for screen and input: a slow or hanging one must not hold up the service.</summary>
public sealed class OnDemandHelperTests
{
    private static readonly TimeSpan Limit = TimeSpan.FromSeconds(60);

    [Fact]
    public async Task HelperThatHangs_CountsAsBroken_InsteadOfBlockingForEver()
    {
        var name = $"mkits-test-{Guid.NewGuid():N}";
        await using var server = new NamedPipeServerStream(name, PipeDirection.InOut, 1, PipeTransmissionMode.Byte, PipeOptions.Asynchronous);
        var pipe = new NamedPipeClientStream(".", name, PipeDirection.InOut, PipeOptions.Asynchronous);
        await Task.WhenAll(server.WaitForConnectionAsync(), pipe.ConnectAsync());
        using var client = new HelperClient(pipe, requestTimeout: TimeSpan.FromMilliseconds(300));
        var lost = 0;
        client.Disconnected += (_, _) => Interlocked.Increment(ref lost);

        // The helper reads nothing and answers nothing (e.g. it hangs in the graphics driver).
        var requests = Task.WhenAll(
            Task.Run(() => client.Capture(1, 60, CancellationToken.None)),
            Task.Run(() => client.Capture(1, 60, CancellationToken.None)));
        var frames = await requests.WaitAsync(Limit);
        await Task.Run(() => client.MovePointer(1, 1)).WaitAsync(Limit);

        Assert.All(frames, Assert.Null);
        Assert.True(client.IsBroken);
        Assert.Equal(1, lost);
    }

    [Fact]
    public async Task SlowStart_CallersWaitOnlyBriefly_AndTheHelperIsUsedLater()
    {
        await using var loopback = await LoopbackHelper.StartAsync(
            new HelperRequestHandler(new OneMonitor(), new SendNothing(), () => { }), requestTimeout: TimeSpan.FromMinutes(2));
        using var ready = new ManualResetEventSlim();
        var starts = 0;
        using var helper = new OnDemandHelper(
            () => 1,
            () =>
            {
                Interlocked.Increment(ref starts);
                ready.Wait();
                return new OnDemandHelper.Running(loopback.Client, 1, () => { });
            },
            startWait: TimeSpan.FromMilliseconds(200));

        Assert.Empty(await Task.Run(helper.GetMonitors).WaitAsync(Limit));
        await Task.Run(() => helper.MovePointer(1, 1)).WaitAsync(Limit); // does not wait again

        ready.Set();
        for (var i = 0; i < 3000 && helper.GetMonitors().Count == 0; i++)
        {
            await Task.Delay(20);
        }

        Assert.Single(helper.GetMonitors());
        Assert.Equal(1, starts);
    }

    [Fact]
    public async Task SessionEnds_WhileTheHelperStarts_StopsItWhenItArrives()
    {
        await using var loopback = await LoopbackHelper.StartAsync(new HelperRequestHandler(new OneMonitor(), new SendNothing(), () => { }));
        using var ready = new ManualResetEventSlim();
        var stopped = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        using var helper = new OnDemandHelper(
            () => 1,
            () =>
            {
                ready.Wait();
                return new OnDemandHelper.Running(loopback.Client, 1, () => stopped.TrySetResult());
            },
            startWait: TimeSpan.FromMilliseconds(50));
        Assert.Empty(helper.GetMonitors());

        helper.Release();
        ready.Set();

        await stopped.Task.WaitAsync(Limit); // no SYSTEM process stays in the user's session
    }

    private sealed class OneMonitor : IScreenSource
    {
        public IReadOnlyList<MonitorDescriptor> GetMonitors() => [new MonitorDescriptor(1, "1", 0, 0, 64, 48, true)];

        public EncodedFrame? Capture(uint monitorId, int quality, CancellationToken cancellationToken) => null;
    }

    private sealed class SendNothing : IInputInjector
    {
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
    }
}
