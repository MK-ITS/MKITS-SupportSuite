// SPDX-License-Identifier: AGPL-3.0-only
// Copyright (C) MK-ITSolutions and contributors

using Google.Protobuf;
using MKITS.SupportSuite.Agent.Core.Features;
using MKITS.SupportSuite.Common.Protocol;
using MKITS.SupportSuite.Common.Protocol.V0;
using ByteChannel = System.Threading.Channels.Channel;

namespace MKITS.SupportSuite.Agent.Core.Tests;

public sealed class ShellHandlerTests : IAsyncDisposable
{
    private readonly FakeShellHost _host = new();
    private readonly RecordingContext _context = new();
    private readonly ShellHandler _handler;

    public ShellHandlerTests() => _handler = new ShellHandler(_host);

    public ValueTask DisposeAsync() => _handler.DisposeAsync();

    [Fact]
    public async Task Open_EchoesInputAsOutput_AndReportsExitCode()
    {
        await Send(new SessionPayload { ShellOpen = new ShellOpen { ShellId = "s1", Type = "bash", Cols = 120, Rows = 30 } });
        var shell = Assert.Single(_host.Started);
        Assert.Equal(("bash", 120, 30), (shell.Type, shell.Columns, shell.Rows));

        await Send(new SessionPayload { ShellData = new ShellData { ShellId = "s1", Data = ByteString.CopyFromUtf8("ls\r") } });
        Assert.Equal("ls\r", await WaitForOutputAsync("s1"));

        await Send(new SessionPayload { ShellResize = new ShellResize { ShellId = "s1", Cols = 9999, Rows = 1 } });
        Assert.Equal((500, 5), (shell.Columns, shell.Rows));

        shell.Exit(3);
        var exit = await WaitForAsync(SessionPayload.BodyOneofCase.ShellExit);
        Assert.Equal(("s1", 3), (exit.ShellExit.ShellId, exit.ShellExit.ExitCode));
    }

    [Theory]
    [InlineData("python")]
    [InlineData("/bin/rm")]
    [InlineData("powershell; calc")]
    public async Task Open_UnknownShellType_IsRefused(string type)
    {
        await Send(new SessionPayload { ShellOpen = new ShellOpen { ShellId = "s1", Type = type, Cols = 80, Rows = 24 } });

        Assert.Empty(_host.Started);
        Assert.Equal(-1, (await WaitForAsync(SessionPayload.BodyOneofCase.ShellExit)).ShellExit.ExitCode);
    }

    [Fact]
    public async Task Open_EmptyType_UsesDefault_AndLimitPerViewer()
    {
        for (var i = 0; i < ShellHandler.MaxShellsPerViewer + 1; i++)
        {
            await Send(new SessionPayload { ShellOpen = new ShellOpen { ShellId = $"s{i}", Cols = 80, Rows = 24 } });
        }

        Assert.Equal(ShellHandler.MaxShellsPerViewer, _host.Started.Count);
        Assert.All(_host.Started, s => Assert.Equal("bash", s.Type));
    }

    [Fact]
    public async Task ViewerCloses_OrLeaves_TerminatesShells()
    {
        await Send(new SessionPayload { ShellOpen = new ShellOpen { ShellId = "a", Type = "bash", Cols = 80, Rows = 24 } });
        await Send(new SessionPayload { ShellOpen = new ShellOpen { ShellId = "b", Type = "sh", Cols = 80, Rows = 24 } });

        await Send(new SessionPayload { ShellExit = new ShellExit { ShellId = "a" } });
        await EventuallyAsync(() => _host.Started[0].Disposed); // in the background

        _handler.OnViewerGone("v1");
        for (var i = 0; i < 100 && !_host.Started[1].Disposed; i++)
        {
            await Task.Delay(10);
        }

        Assert.True(_host.Started[1].Disposed);
    }

    [Fact]
    public async Task Elevated_WithoutElevatedHost_IsRefused()
    {
        await Send(new SessionPayload { ShellOpen = new ShellOpen { ShellId = "s1", Cols = 80, Rows = 24, Elevated = true } });

        Assert.Empty(_host.Started);
        Assert.Equal(-1, (await WaitForAsync(SessionPayload.BodyOneofCase.ShellExit)).ShellExit.ExitCode);
    }

    [Fact]
    public async Task Elevated_UsesTheElevatedHost_NormalNeedsTheNormalHost()
    {
        var elevatedHost = new FakeShellHost();
        await using var handler = new ShellHandler(host: null, elevatedHost);

        await handler.HandleAsync(_context, "v1", new SessionPayload { ShellOpen = new ShellOpen { ShellId = "a", Cols = 80, Rows = 24, Elevated = true } }, CancellationToken.None);
        await handler.HandleAsync(_context, "v1", new SessionPayload { ShellOpen = new ShellOpen { ShellId = "b", Cols = 80, Rows = 24 } }, CancellationToken.None);

        Assert.Equal("bash", Assert.Single(elevatedHost.Started).Type);
        var refused = await WaitForAsync(SessionPayload.BodyOneofCase.ShellExit);
        Assert.Equal(("b", -1), (refused.ShellExit.ShellId, refused.ShellExit.ExitCode));
    }

    [Theory]
    [InlineData(true, false)] // Windows: elevated request to the elevated host
    [InlineData(false, true)] // Linux service: the normal host is root too
    public async Task AdminShells_NeedTheShellAdminPermission(bool elevated, bool hostIsAdmin)
    {
        var admin = new FakeShellHost();
        await using var handler = new ShellHandler(hostIsAdmin ? admin : null, admin, hostIsAdmin);
        var open = new SessionPayload { ShellOpen = new ShellOpen { ShellId = "s1", Cols = 80, Rows = 24, Elevated = elevated } };

        _context.Permissions = ViewerPermissions.All & ~ViewerPermissions.ShellAdmin;
        await handler.HandleAsync(_context, "v1", open, CancellationToken.None);
        Assert.Empty(admin.Started); // never downgraded to something else either
        Assert.Equal(-1, (await WaitForAsync(SessionPayload.BodyOneofCase.ShellExit)).ShellExit.ExitCode);

        _context.Permissions = ViewerPermissions.View | ViewerPermissions.Shell | ViewerPermissions.ShellAdmin;
        await handler.HandleAsync(_context, "v1", open, CancellationToken.None);
        Assert.Single(admin.Started);
    }

    [Fact]
    public async Task UserShells_NeedNoAdminPermission()
    {
        _context.Permissions = ViewerPermissions.View | ViewerPermissions.Shell;

        await Send(new SessionPayload { ShellOpen = new ShellOpen { ShellId = "s1", Cols = 80, Rows = 24 } });

        Assert.Single(_host.Started);
    }

    private Task Send(SessionPayload payload) => _handler.HandleAsync(_context, "v1", payload, CancellationToken.None);

    [Fact]
    public async Task Output_StopsAtTheWindow_UntilTheViewerAcknowledges()
    {
        await Send(new SessionPayload { ShellOpen = new ShellOpen { ShellId = "s1", Type = "bash" } });
        var chunk = new byte[ShellHandler.OutputChunkSize];
        var windowChunks = (int)(ShellHandler.StartOutputWindow / chunk.Length);
        for (var i = 0; i < windowChunks + 4; i++)
        {
            await Send(new SessionPayload { ShellData = new ShellData { ShellId = "s1", Data = ByteString.CopyFrom(chunk) } }); // echoed as output
        }

        await WaitForOutputChunksAsync(windowChunks);
        await Task.Delay(100);
        Assert.Equal(windowChunks, OutputChunks()); // a flood waits for the viewer

        await Send(new SessionPayload { ShellAck = new ShellAck { ShellId = "s1", Received = (ulong)chunk.Length } });
        await WaitForOutputChunksAsync(windowChunks + 1);
        await Task.Delay(100);
        Assert.Equal(windowChunks + 1, OutputChunks());

        await Send(new SessionPayload { ShellAck = new ShellAck { ShellId = "s1", Received = (ulong)ShellHandler.OutputWindow * 2 } });
        await WaitForOutputChunksAsync(windowChunks + 4);
        Assert.Equal(windowChunks + 4, OutputChunks());
    }

    private int OutputChunks() => _context.Sent.Count(s => s.Payload.BodyCase == SessionPayload.BodyOneofCase.ShellData);

    private async Task WaitForOutputChunksAsync(int count)
    {
        for (var i = 0; i < 500 && OutputChunks() < count; i++)
        {
            await Task.Delay(10);
        }
    }

    private async Task<string> WaitForOutputAsync(string shellId, int length = 1)
    {
        for (var i = 0; i < 200; i++)
        {
            var output = string.Concat(_context.Sent.Where(s => s.Payload.BodyCase == SessionPayload.BodyOneofCase.ShellData && s.Payload.ShellData.ShellId == shellId)
                .Select(s => s.Payload.ShellData.Data.ToStringUtf8()));
            if (output.Length >= length)
            {
                return output;
            }

            await Task.Delay(10);
        }

        return string.Empty;
    }

    private async Task<SessionPayload> WaitForAsync(SessionPayload.BodyOneofCase bodyCase)
    {
        for (var i = 0; i < 1000; i++)
        {
            var found = _context.Sent.FirstOrDefault(s => s.Payload.BodyCase == bodyCase);
            if (found.Payload is not null)
            {
                return found.Payload;
            }

            await Task.Delay(10);
        }

        throw new TimeoutException(bodyCase.ToString());
    }

    [Fact]
    public async Task Input_NobodyReads_DoesNotHoldUpTheSession()
    {
        // A program that does not read its input, or whose output waits for the acknowledgment: that one arrives
        // through the same loop as the input.
        await Send(new SessionPayload { ShellOpen = new ShellOpen { ShellId = "s1", Cols = 80, Rows = 24 } });
        var shell = Assert.Single(_host.Started);
        var reading = shell.HoldInput = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);

        for (var i = 0; i < 3; i++)
        {
            await Send(new SessionPayload { ShellData = new ShellData { ShellId = "s1", Data = ByteString.CopyFromUtf8($"{i}") } }).WaitAsync(Limit);
        }

        await Send(new SessionPayload { ShellResize = new ShellResize { ShellId = "s1", Cols = 100, Rows = 30 } }).WaitAsync(Limit);
        Assert.Equal((100, 30), (shell.Columns, shell.Rows));

        reading.SetResult();
        Assert.Equal("012", await WaitForOutputAsync("s1", length: 3)); // in order
    }

    [Fact]
    public async Task Input_TooMuchIsWaiting_EndsTheShell()
    {
        await Send(new SessionPayload { ShellOpen = new ShellOpen { ShellId = "s1", Cols = 80, Rows = 24 } });
        var shell = Assert.Single(_host.Started);
        shell.HoldInput = new TaskCompletionSource();
        var chunk = ByteString.CopyFrom(new byte[ShellHandler.MaxInputSize]);

        for (long sent = 0; sent <= ShellHandler.MaxPendingInput; sent += chunk.Length)
        {
            await Send(new SessionPayload { ShellData = new ShellData { ShellId = "s1", Data = chunk } }).WaitAsync(Limit);
        }

        Assert.Equal(129, (await WaitForAsync(SessionPayload.BodyOneofCase.ShellExit)).ShellExit.ExitCode);
        await EventuallyAsync(() => shell.Disposed);
    }

    [Fact]
    public async Task Exit_BackgroundProgramKeepsTheTerminalOpen_IsReportedAnyway()
    {
        await Send(new SessionPayload { ShellOpen = new ShellOpen { ShellId = "s1", Cols = 80, Rows = 24 } });
        var shell = Assert.Single(_host.Started);

        shell.ExitButKeepOutput(4);

        Assert.Equal(4, (await WaitForAsync(SessionPayload.BodyOneofCase.ShellExit)).ShellExit.ExitCode);
        await EventuallyAsync(() => shell.Disposed);
    }

    [Fact]
    public async Task Exit_WhileTheViewerDoesNotAcknowledge_IsReported_EvenWithEndlessOutput()
    {
        await Send(new SessionPayload { ShellOpen = new ShellOpen { ShellId = "s1", Type = "bash" } });
        var shell = Assert.Single(_host.Started);
        var chunk = ByteString.CopyFrom(new byte[ShellHandler.OutputChunkSize]);
        var windowChunks = (int)(ShellHandler.StartOutputWindow / chunk.Length);
        for (var i = 0; i < windowChunks * 8; i++) // the window is full, and a background program writes on
        {
            await Send(new SessionPayload { ShellData = new ShellData { ShellId = "s1", Data = chunk } });
        }

        await WaitForOutputChunksAsync(windowChunks);
        shell.ExitButKeepOutput(6);

        Assert.Equal(6, (await WaitForAsync(SessionPayload.BodyOneofCase.ShellExit)).ShellExit.ExitCode);
        Assert.Equal(windowChunks + (int)(ShellHandler.OutputWindow / chunk.Length), OutputChunks()); // what was left, but not without end
        await EventuallyAsync(() => shell.Disposed);
    }

    [Fact]
    public async Task Close_ThatTakesLong_DoesNotHoldUpTheSession_NorRemoveANewShellWithTheSameId()
    {
        await Send(new SessionPayload { ShellOpen = new ShellOpen { ShellId = "s1", Cols = 80, Rows = 24 } });
        var closing = _host.Started[0].HoldDispose = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);

        await Send(new SessionPayload { ShellExit = new ShellExit { ShellId = "s1" } }).WaitAsync(Limit);
        await Send(new SessionPayload { ShellOpen = new ShellOpen { ShellId = "s1", Cols = 80, Rows = 24 } }).WaitAsync(Limit);
        closing.SetResult();
        await EventuallyAsync(() => _host.Started[0].Disposed);
        await Task.Delay(100);

        await Send(new SessionPayload { ShellData = new ShellData { ShellId = "s1", Data = ByteString.CopyFromUtf8("new") } });
        Assert.Equal("new", await WaitForOutputAsync("s1", length: 3));
    }

    private static readonly TimeSpan Limit = TimeSpan.FromSeconds(5);

    private static async Task EventuallyAsync(Func<bool> condition)
    {
        for (var i = 0; i < 500 && !condition(); i++)
        {
            await Task.Delay(20);
        }

        Assert.True(condition());
    }

    internal sealed class FakeShellHost : IShellHost
    {
        public List<FakeShell> Started { get; } = [];

        public IReadOnlyList<string> AvailableShells { get; } = ["bash", "sh"];

        public IShellProcess Start(string type, int columns, int rows)
        {
            var shell = new FakeShell(type, columns, rows);
            Started.Add(shell);
            return shell;
        }
    }

    /// <summary>Echoes input to output; exits on request.</summary>
    internal sealed class FakeShell(string type, int columns, int rows) : IShellProcess
    {
        private readonly ChannelStream _output = new();
        private readonly TaskCompletionSource<int> _exited = new(TaskCreationOptions.RunContinuationsAsynchronously);

        public string Type { get; } = type;

        public int Columns { get; private set; } = columns;

        public int Rows { get; private set; } = rows;

        public bool Disposed { get; private set; }

        public Stream Output => _output;

        public Task<int> Exited => _exited.Task;

        /// <summary>When set, writing blocks until it completes (as a full pipe does, also when canceled).</summary>
        public TaskCompletionSource? HoldInput { get; set; }

        /// <summary>When set, closing takes until it completes.</summary>
        public TaskCompletionSource? HoldDispose { get; set; }

        public async Task WriteAsync(ReadOnlyMemory<byte> input, CancellationToken cancellationToken)
        {
            if (HoldInput is { } hold)
            {
                await hold.Task.ConfigureAwait(false);
            }

            _output.Push(input.ToArray());
        }

        /// <summary>A program in the background still holds the terminal.</summary>
        public void ExitButKeepOutput(int code) => _exited.TrySetResult(code);

        public void Resize(int columns, int rows) => (Columns, Rows) = (columns, rows);

        public void Exit(int code)
        {
            _exited.TrySetResult(code);
            _output.Complete();
        }

        public async ValueTask DisposeAsync()
        {
            if (HoldDispose is { } hold)
            {
                await hold.Task.ConfigureAwait(false);
            }

            Disposed = true;
            Exit(-1);
        }
    }

    private sealed class ChannelStream : Stream
    {
        private readonly System.Threading.Channels.Channel<byte[]> _channel = ByteChannel.CreateUnbounded<byte[]>();

        public override bool CanRead => true;

        public override bool CanSeek => false;

        public override bool CanWrite => false;

        public override long Length => throw new NotSupportedException();

        public override long Position { get => throw new NotSupportedException(); set => throw new NotSupportedException(); }

        public void Push(byte[] data) => _channel.Writer.TryWrite(data);

        public void Complete() => _channel.Writer.TryComplete();

        public override async ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken cancellationToken = default)
        {
            if (!await _channel.Reader.WaitToReadAsync(cancellationToken).ConfigureAwait(false) || !_channel.Reader.TryRead(out var data))
            {
                return 0;
            }

            data.CopyTo(buffer);
            return data.Length;
        }

        public override int Read(byte[] buffer, int offset, int count) => throw new NotSupportedException();

        public override void Flush()
        {
        }

        public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();

        public override void SetLength(long value) => throw new NotSupportedException();

        public override void Write(byte[] buffer, int offset, int count) => throw new NotSupportedException();
    }
}
