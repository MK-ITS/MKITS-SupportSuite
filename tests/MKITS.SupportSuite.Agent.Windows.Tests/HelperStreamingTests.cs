// SPDX-License-Identifier: AGPL-3.0-only
// Copyright (C) MK-ITSolutions and contributors

using System.IO.Pipes;
using MKITS.SupportSuite.Agent.Core.Features;
using MKITS.SupportSuite.Agent.Windows.Elevation;
using MKITS.SupportSuite.Agent.Windows.Platform;
using MKITS.SupportSuite.Common.Protocol.V0;

namespace MKITS.SupportSuite.Agent.Windows.Tests;

/// <summary>H.264 through the privileged helper: the pipe protocol end to end, its limits, and switching sides.</summary>
public sealed class HelperStreamingTests
{
    [Fact]
    public async Task HelperClient_StreamsThroughThePipe()
    {
        var screen = new FakeSource(VideoCodec.H264);
        await using var helper = await LoopbackHelper.StartAsync(new HelperRequestHandler(screen, new FakeInput(), () => { }));

        Assert.Equal([VideoCodec.H264], helper.Client.StreamCodecs);
        var first = helper.Client.CaptureStream(1, "viewer-1", VideoCodec.H264, 60, keyframe: true, CancellationToken.None);
        var second = helper.Client.CaptureStream(1, "viewer-1", VideoCodec.H264, 60, keyframe: false, CancellationToken.None);
        var jpeg = helper.Client.Capture(1, 60, CancellationToken.None);
        helper.Client.ReleaseStream("viewer-1");
        _ = helper.Client.GetMonitors(); // a request with a response: the release before it has been handled

        Assert.Equal((VideoCodec.H264, true), (first!.Codec, first.Keyframe));
        Assert.Equal((VideoCodec.H264, false), (second!.Codec, second.Keyframe));
        Assert.Equal([1, 2, 3], second.Data);
        Assert.Equal((VideoCodec.Jpeg, true), (jpeg!.Codec, jpeg.Keyframe));
        Assert.Equal(["viewer-1"], screen.Released);
    }

    [Fact]
    public async Task Input_DoesNotWaitForThePicture()
    {
        using var screen = new HangingSource();
        var input = new NotingInput();
        await using var helper = await LoopbackHelper.StartAsync(new HelperRequestHandler(screen, input, () => { }), requestTimeout: TimeSpan.FromMinutes(3));
        var capturing = Task.Run(() => helper.Client.Capture(1, 60, CancellationToken.None));
        await screen.Capturing.Task.WaitAsync(TimeSpan.FromSeconds(60));

        await Task.Run(() => helper.Client.Key("KeyA", down: true)).WaitAsync(TimeSpan.FromSeconds(60));
        Assert.Equal("KeyA", await input.Pressed.Task.WaitAsync(TimeSpan.FromSeconds(60)));
        Assert.False(capturing.IsCompleted);

        screen.Finish.Set();
        Assert.Equal([7], (await capturing.WaitAsync(TimeSpan.FromSeconds(60)))!.Data);
        Assert.False(helper.Client.IsBroken);
    }

    [Fact]
    public async Task ClientThatLeavesDuringACapture_IsServedToTheEnd_SoTheScreenCanBeClosed()
    {
        var name = $"mkits-test-{Guid.NewGuid():N}";
        using var screen = new HangingSource();
        await using var server = new NamedPipeServerStream(name, PipeDirection.InOut, 1, PipeTransmissionMode.Byte, PipeOptions.Asynchronous);
        var pipe = new NamedPipeClientStream(".", name, PipeDirection.InOut, PipeOptions.Asynchronous);
        await Task.WhenAll(server.WaitForConnectionAsync(), pipe.ConnectAsync());
        var serving = new HelperServer(server, new HelperRequestHandler(screen, new FakeInput(), () => { }), Task.Run, Task.Run, finishTimeout: TimeSpan.FromMinutes(2)).ServeAsync();
        await HelperProtocol.WriteAsync(pipe, HelperProtocol.Build(HelperRequest.Capture, w =>
        {
            w.Write(1u);
            w.Write(60);
        }), CancellationToken.None);
        await screen.Capturing.Task.WaitAsync(TimeSpan.FromSeconds(60));

        await pipe.DisposeAsync();
        await Task.Delay(200);
        Assert.False(serving.IsCompleted);
        screen.Finish.Set();

        Assert.Equal(0, await serving.WaitAsync(TimeSpan.FromSeconds(60)));
    }

    [Fact]
    public async Task MalformedRequest_EndsTheHelper()
    {
        var name = $"mkits-test-{Guid.NewGuid():N}";
        await using var server = new NamedPipeServerStream(name, PipeDirection.InOut, 1, PipeTransmissionMode.Byte, PipeOptions.Asynchronous);
        await using var pipe = new NamedPipeClientStream(".", name, PipeDirection.InOut, PipeOptions.Asynchronous);
        await Task.WhenAll(server.WaitForConnectionAsync(), pipe.ConnectAsync());
        var serving = new HelperServer(server, new HelperRequestHandler(new FakeSource(), new FakeInput(), () => { }), Task.Run, Task.Run).ServeAsync();

        await HelperProtocol.WriteAsync(pipe, [200], CancellationToken.None); // on the screen thread: noticed while the next message is awaited

        Assert.Equal(5, await serving.WaitAsync(TimeSpan.FromSeconds(60)));
    }

    /// <summary>A computer that takes ages for a picture.</summary>
    private sealed class HangingSource : IScreenSource, IDisposable
    {
        public TaskCompletionSource Capturing { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);

        public ManualResetEventSlim Finish { get; } = new();

        public IReadOnlyList<MonitorDescriptor> GetMonitors() => [];

        public EncodedFrame? Capture(uint monitorId, int quality, CancellationToken cancellationToken)
        {
            Capturing.TrySetResult();
            Finish.Wait(TimeSpan.FromMinutes(2), cancellationToken);
            return new EncodedFrame(VideoCodec.Jpeg, 64, 48, [7], Keyframe: true);
        }

        public void Dispose() => Finish.Dispose();
    }

    private sealed class NotingInput : IInputInjector
    {
        public TaskCompletionSource<string> Pressed { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);

        public void MovePointer(int x, int y)
        {
        }

        public void SetButton(PointerButtons button, bool down)
        {
        }

        public void Wheel(int deltaX, int deltaY)
        {
        }

        public void Key(string code, bool down) => Pressed.TrySetResult(code);

        public void Text(string text)
        {
        }

        public void Special(SpecialKeyKind kind)
        {
        }
    }

    [Fact]
    public void Handler_RefusesUnsupportedCodecsTooManyStreamsAndBadKeys()
    {
        var screen = new FakeSource(VideoCodec.H264);
        var handler = new HelperRequestHandler(screen, new FakeInput(), () => { });

        Assert.False(HasFrame(handler.Handle(StreamRequest("v", VideoCodec.Jpeg))));
        for (var i = 0; i < HelperRequestHandler.MaxStreams; i++)
        {
            Assert.True(HasFrame(handler.Handle(StreamRequest($"v{i}", VideoCodec.H264))));
        }

        Assert.False(HasFrame(handler.Handle(StreamRequest("one-too-many", VideoCodec.H264))));
        Assert.True(HasFrame(handler.Handle(StreamRequest("v0", VideoCodec.H264)))); // existing streams go on
        Assert.Throws<InvalidDataException>(() => handler.Handle(StreamRequest(new string('x', HelperRequestHandler.MaxStreamKeyLength + 1), VideoCodec.H264)));
        Assert.Throws<InvalidDataException>(() => handler.Handle(StreamRequest(string.Empty, VideoCodec.H264)));

        // Releasing frees a slot; unknown keys are ignored (never forwarded).
        Assert.Null(handler.Handle(HelperProtocol.Build(HelperRequest.ReleaseStream, w => w.Write("v3"))));
        Assert.Null(handler.Handle(HelperProtocol.Build(HelperRequest.ReleaseStream, w => w.Write("never-opened"))));
        Assert.True(HasFrame(handler.Handle(StreamRequest("one-too-many", VideoCodec.H264))));
        Assert.Equal(["v3"], screen.Released);
    }

    [Fact]
    public void Switchable_ReleasesTheOldSidesStream_AndForcesAKeyframe()
    {
        var own = new FakeSource(VideoCodec.H264);
        var helper = new FakeSource(VideoCodec.H264);
        var jpegOnly = new FakeSource();
        var switchable = new SwitchableScreenSource(own);

        switchable.CaptureStream(1, "v", VideoCodec.H264, 60, keyframe: true, CancellationToken.None);
        switchable.CaptureStream(1, "v", VideoCodec.H264, 60, keyframe: false, CancellationToken.None);
        switchable.Current = helper;
        switchable.CaptureStream(1, "v", VideoCodec.H264, 60, keyframe: false, CancellationToken.None);
        switchable.Current = jpegOnly;
        var fallback = switchable.CaptureStream(1, "v", VideoCodec.H264, 60, keyframe: false, CancellationToken.None);
        switchable.Current = own;
        switchable.CaptureStream(1, "v", VideoCodec.H264, 60, keyframe: false, CancellationToken.None);
        switchable.ReleaseStream("v");
        switchable.ReleaseStream("v");

        Assert.Equal([true, false, true], own.StreamKeyframes); // back on its own side after the JPEG detour: a fresh start
        Assert.Equal([true], helper.StreamKeyframes);
        Assert.Equal(["v", "v"], own.Released); // when the helper took over, and at the end
        Assert.Equal(["v"], helper.Released); // when the JPEG-only side took over
        Assert.Equal(VideoCodec.Jpeg, fallback!.Codec);
    }

    [Fact]
    public async Task HelperClient_MalformedFrameResponse_IsNoFrame()
    {
        var name = $"mkits-test-{Guid.NewGuid():N}";
        await using var server = new NamedPipeServerStream(name, PipeDirection.InOut, 1, PipeTransmissionMode.Byte, PipeOptions.Asynchronous);
        var pipe = new NamedPipeClientStream(".", name, PipeDirection.InOut, PipeOptions.Asynchronous);
        await Task.WhenAll(server.WaitForConnectionAsync(), pipe.ConnectAsync());
        using var client = new HelperClient(pipe, requestTimeout: TimeSpan.FromMinutes(2));
        var answers = Task.Run(async () =>
        {
            foreach (var length in new[] { int.MaxValue, -1, 2 })
            {
                _ = await HelperProtocol.ReadAsync(server, CancellationToken.None);
                await HelperProtocol.WriteAsync(server, HelperProtocol.Build(HelperRequest.Capture, w =>
                {
                    w.Write(true);
                    w.Write((int)VideoCodec.Jpeg);
                    w.Write(64);
                    w.Write(48);
                    w.Write(true);
                    w.Write(length);
                    w.Write((byte)1); // one byte of data, whatever the header claims
                }), CancellationToken.None);
            }
        });

        for (var i = 0; i < 3; i++)
        {
            Assert.Null(client.Capture(1, 60, CancellationToken.None));
        }

        await answers;
        Assert.False(client.IsBroken);
    }

    private static byte[] StreamRequest(string key, VideoCodec codec) => HelperProtocol.Build(HelperRequest.CaptureStream, w =>
    {
        w.Write(1u);
        w.Write(key);
        w.Write((int)codec);
        w.Write(60);
        w.Write(false);
    });

    private static bool HasFrame(byte[]? response) => response is { Length: > 1 } && response[1] != 0;

    internal sealed class FakeSource(params VideoCodec[] streams) : IScreenSource
    {
        public List<string> Released { get; } = [];

        public List<bool> StreamKeyframes { get; } = [];

        public IReadOnlyCollection<VideoCodec> StreamCodecs => streams;

        public IReadOnlyList<MonitorDescriptor> GetMonitors() => [new MonitorDescriptor(1, "1", 0, 0, 64, 48, true)];

        public EncodedFrame? Capture(uint monitorId, int quality, CancellationToken cancellationToken) =>
            new(VideoCodec.Jpeg, 64, 48, [0xFF, 0xD8], Keyframe: true);

        public EncodedFrame? CaptureStream(uint monitorId, string streamKey, VideoCodec codec, int quality, bool keyframe, CancellationToken cancellationToken)
        {
            StreamKeyframes.Add(keyframe);
            return new EncodedFrame(codec, 64, 48, [1, 2, 3], keyframe);
        }

        public void ReleaseStream(string streamKey) => Released.Add(streamKey);
    }

    internal sealed class FakeInput : IInputInjector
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
