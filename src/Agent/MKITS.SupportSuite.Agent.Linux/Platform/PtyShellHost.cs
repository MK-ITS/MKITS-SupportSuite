// SPDX-License-Identifier: AGPL-3.0-only
// Copyright (C) MK-ITSolutions and contributors

using System.Runtime.InteropServices;
using System.Text;
using Microsoft.Win32.SafeHandles;
using MKITS.SupportSuite.Agent.Core.Features;
using MKITS.SupportSuite.Agent.Linux.Native;

namespace MKITS.SupportSuite.Agent.Linux.Platform;

/// <summary>
/// Shells on a pseudo terminal (docs/protocol.md §5, channel SHELL). The shell is started through
/// <c>setsid --ctty</c>, so it becomes a session leader with the PTY as controlling terminal (job control works).
/// It runs with the rights of the agent process. <paramref name="umask"/> (three octal digits) replaces the inherited
/// file-creation mask: the service runs with <c>UMask=0077</c> to protect its own files, and a root shell that inherited
/// it would create every file and folder for root alone (web content, configuration read by other services).
/// </summary>
internal sealed class PtyShellHost(string? umask = null) : IShellHost
{
    private static readonly (string Type, string Path)[] Candidates =
    [
        ("bash", "/bin/bash"),
        ("zsh", "/bin/zsh"),
        ("sh", "/bin/sh"),
    ];

    public IReadOnlyList<string> AvailableShells { get; } =
        Candidates.Where(c => File.Exists(c.Path)).Select(c => c.Type).ToList();

    public IShellProcess Start(string type, int columns, int rows)
    {
        var path = Candidates.FirstOrDefault(c => c.Type == type).Path
            ?? throw new InvalidOperationException("Unknown shell type.");
        return PtyShellProcess.Start(path, columns, rows, umask);
    }
}

/// <summary>A shell on a PTY: master side as stream, resize via <c>TIOCSWINSZ</c>, exit code via <c>waitpid</c>.</summary>
internal sealed class PtyShellProcess : IShellProcess
{
    private const string SetSid = "/usr/bin/setsid";

    private readonly PtyMaster _master;
    private readonly int _pid;
    private readonly TaskCompletionSource<int> _exited = new(TaskCreationOptions.RunContinuationsAsynchronously);
    private int _disposed;

    private PtyShellProcess(int master, int pid)
    {
        _master = new PtyMaster(master);
        _pid = pid;
        Output = new PtyOutputStream(_master);
        var waiter = new Thread(Wait) { IsBackground = true, Name = "MKITS shell wait" };
        waiter.Start();
    }

    public Stream Output { get; }

    public Task<int> Exited => _exited.Task;

    public static PtyShellProcess Start(string shell, int columns, int rows, string? umask = null)
    {
        if (umask is not null && (umask.Length != 3 || !umask.All(c => c is >= '0' and <= '7')))
        {
            throw new ArgumentException("The umask must be three octal digits.", nameof(umask));
        }

        // Close-on-exec: without it, every program started later inherits the master side – for the service that includes
        // the session window, which runs as the logged-on user and could then type into a root shell. Non-blocking: a
        // read or write that waits for ever could not be stopped (see PtyMaster).
        var master = LibcNative.PosixOpenPt(
            LibcNative.ReadWrite | LibcNative.NoControllingTerminal | LibcNative.CloseOnExec | LibcNative.NonBlocking);
        if (master < 0)
        {
            throw new IOException($"Cannot create a pseudo terminal ({Marshal.GetLastPInvokeError()}).");
        }

        if (LibcNative.GrantPt(master) != 0 || LibcNative.UnlockPt(master) != 0)
        {
            var error = Marshal.GetLastPInvokeError();
            _ = LibcNative.Close(master);
            throw new IOException($"Cannot prepare the pseudo terminal ({error}).");
        }

        var nameBuffer = new byte[256];
        if (LibcNative.PtsNameR(master, nameBuffer, (nuint)nameBuffer.Length) != 0)
        {
            _ = LibcNative.Close(master);
            throw new IOException("Cannot resolve the pseudo terminal.");
        }

        var slaveName = Encoding.UTF8.GetString(nameBuffer, 0, Array.IndexOf(nameBuffer, (byte)0));
        var slave = LibcNative.Open(slaveName, LibcNative.ReadWrite | LibcNative.NoControllingTerminal | LibcNative.CloseOnExec);
        if (slave < 0)
        {
            _ = LibcNative.Close(master);
            throw new IOException("Cannot open the pseudo terminal.");
        }

        try
        {
            Permanent.InheritedDescriptors.KeepPrivate();
            Resize(master, columns, rows);
            // With a umask: a tiny sh sets it and replaces itself with the login shell (same process, no extra layer).
            string[] argv = umask is null
                ? [SetSid, "--ctty", "--wait", shell, "-l"]
                : [SetSid, "--ctty", "--wait", "/bin/sh", "-c", $"umask {umask}; exec \"$0\" -l", shell];
            var pid = Spawn(master, slave, argv);
            return new PtyShellProcess(master, pid);
        }
        catch
        {
            _ = LibcNative.Close(master);
            throw;
        }
        finally
        {
            _ = LibcNative.Close(slave);
        }
    }

    public Task WriteAsync(ReadOnlyMemory<byte> input, CancellationToken cancellationToken) =>
        Task.Run(() => _master.Write(input.Span, cancellationToken), cancellationToken);

    public void Resize(int columns, int rows) => _master.Use(fd => Resize(fd, columns, rows));

    public async ValueTask DisposeAsync()
    {
        if (Interlocked.Exchange(ref _disposed, 1) != 0)
        {
            return;
        }

        if (!_exited.Task.IsCompleted)
        {
            _ = LibcNative.Kill(_pid, LibcNative.SignalHangUp);
            if (await Task.WhenAny(_exited.Task, Task.Delay(TimeSpan.FromSeconds(2))).ConfigureAwait(false) != _exited.Task)
            {
                _ = LibcNative.Kill(_pid, LibcNative.SignalKill);
            }
        }

        _master.Dispose(); // the kernel hangs up on whatever still runs in this terminal
    }

    private static void Resize(int master, int columns, int rows)
    {
        var size = new LibcNative.WindowSize { Columns = (ushort)columns, Rows = (ushort)rows };
        _ = LibcNative.IoctlWindowSize(master, LibcNative.SetWindowSize, ref size);
    }

    /// <summary><c>posix_spawn</c> with the slave as stdin/stdout/stderr (no fork of the .NET process).</summary>
    private static int Spawn(int master, int slave, string[] argv)
    {
        var environment = Environment.GetEnvironmentVariables().Keys.Cast<string>()
            .Where(k => k is not "TERM" and not "COLUMNS" and not "LINES")
            .Select(k => $"{k}={Environment.GetEnvironmentVariable(k)}")
            .Append("TERM=xterm-256color")
            .ToArray();

        var actions = Marshal.AllocHGlobal(256); // posix_spawn_file_actions_t is 80 bytes on glibc
        var argvBlock = ToNativeArray(argv);
        var envBlock = ToNativeArray(environment);
        try
        {
            _ = LibcNative.FileActionsInit(actions);
            _ = LibcNative.FileActionsAddDup2(actions, slave, 0);
            _ = LibcNative.FileActionsAddDup2(actions, slave, 1);
            _ = LibcNative.FileActionsAddDup2(actions, slave, 2);
            _ = LibcNative.FileActionsAddClose(actions, master);
            var result = LibcNative.PosixSpawn(out var pid, argv[0], actions, 0, argvBlock, envBlock);
            return result == 0 ? pid : throw new IOException($"Cannot start the shell ({result}).");
        }
        finally
        {
            _ = LibcNative.FileActionsDestroy(actions);
            Marshal.FreeHGlobal(actions);
            FreeNativeArray(argvBlock, argv.Length);
            FreeNativeArray(envBlock, environment.Length);
        }
    }

    private static nint ToNativeArray(string[] values)
    {
        var block = Marshal.AllocHGlobal((values.Length + 1) * IntPtr.Size);
        for (var i = 0; i < values.Length; i++)
        {
            Marshal.WriteIntPtr(block, i * IntPtr.Size, Marshal.StringToCoTaskMemUTF8(values[i]));
        }

        Marshal.WriteIntPtr(block, values.Length * IntPtr.Size, 0);
        return block;
    }

    private static void FreeNativeArray(nint block, int count)
    {
        for (var i = 0; i < count; i++)
        {
            Marshal.FreeCoTaskMem(Marshal.ReadIntPtr(block, i * IntPtr.Size));
        }

        Marshal.FreeHGlobal(block);
    }

    private void Wait()
    {
        int status;
        while (LibcNative.WaitPid(_pid, out status, 0) < 0 && Marshal.GetLastPInvokeError() == 4 /* EINTR */)
        {
        }

        // WIFEXITED → WEXITSTATUS; killed by a signal → 128 + signal (shell convention)
        _exited.TrySetResult((status & 0x7F) == 0 ? (status >> 8) & 0xFF : 128 + (status & 0x7F));
    }

    /// <summary>
    /// The master side. Reads and writes wait in short steps and stop when it is disposed: a program that the shell left
    /// in the background keeps the terminal open, and a plain read would then never return.
    /// </summary>
    private sealed class PtyMaster(int fd) : IDisposable
    {
        private const int StepMilliseconds = 200;

        private readonly SafeFileHandle _handle = new(fd, ownsHandle: true);
        private volatile bool _disposed;

        /// <summary>0 at the end of the output (after the last program has gone, reading fails with EIO).</summary>
        public unsafe int Read(Span<byte> buffer, CancellationToken cancellationToken)
        {
            var count = 0;
            fixed (byte* start = buffer)
            {
                var target = start;
                var length = buffer.Length;
                Use(master =>
                {
                    while (WaitFor(master, LibcNative.PollIn, cancellationToken))
                    {
                        var read = LibcNative.Read(master, target, (nuint)length);
                        if (read >= 0 || !IsTemporary())
                        {
                            count = (int)Math.Max(read, 0);
                            return;
                        }
                    }
                });
            }

            return count;
        }

        /// <exception cref="IOException">The shell has gone.</exception>
        public unsafe void Write(ReadOnlySpan<byte> data, CancellationToken cancellationToken)
        {
            var written = 0;
            fixed (byte* start = data)
            {
                var source = start;
                var length = data.Length;
                Use(master =>
                {
                    while (written < length && WaitFor(master, LibcNative.PollOut, cancellationToken))
                    {
                        var count = LibcNative.Write(master, source + written, (nuint)(length - written));
                        if (count > 0)
                        {
                            written += (int)count;
                        }
                        else if (count < 0 && !IsTemporary())
                        {
                            return;
                        }
                    }
                });
            }

            if (written < data.Length)
            {
                throw new IOException("The shell does not take input any more.");
            }
        }

        /// <summary>Nothing happens after disposal; the number may belong to another file by then.</summary>
        public void Use(Action<int> action)
        {
            var added = false;
            try
            {
                _handle.DangerousAddRef(ref added);
                action((int)_handle.DangerousGetHandle());
            }
            catch (ObjectDisposedException)
            {
                // ended meanwhile
            }
            finally
            {
                if (added)
                {
                    _handle.DangerousRelease();
                }
            }
        }

        public void Dispose()
        {
            _disposed = true;
            _handle.Dispose(); // closed once the last read or write has left, at most one step later
        }

        private static bool IsTemporary() => Marshal.GetLastPInvokeError() is LibcNative.ErrorTryAgain or LibcNative.ErrorInterrupted;

        /// <summary><c>false</c> once it is disposed, or for writing when no program is left in the terminal.</summary>
        private bool WaitFor(int master, short events, CancellationToken cancellationToken)
        {
            while (!_disposed)
            {
                cancellationToken.ThrowIfCancellationRequested();
                var poll = new LibcNative.PollFd { Fd = master, Events = events };
                if (LibcNative.Poll(ref poll, 1, StepMilliseconds) > 0)
                {
                    // Hung up: reading still delivers what is left and then says so, writing would be tried for ever.
                    return (poll.ReceivedEvents & events) != 0 || events == LibcNative.PollIn;
                }
            }

            return false;
        }
    }

    private sealed class PtyOutputStream(PtyMaster master) : Stream
    {
        public override bool CanRead => true;

        public override bool CanSeek => false;

        public override bool CanWrite => false;

        public override long Length => throw new NotSupportedException();

        public override long Position
        {
            get => throw new NotSupportedException();
            set => throw new NotSupportedException();
        }

        public override ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken cancellationToken = default) =>
            new(Task.Run(() => master.Read(buffer.Span, cancellationToken), cancellationToken));

        public override int Read(byte[] buffer, int offset, int count) => master.Read(buffer.AsSpan(offset, count), CancellationToken.None);

        public override void Flush()
        {
        }

        public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();

        public override void SetLength(long value) => throw new NotSupportedException();

        public override void Write(byte[] buffer, int offset, int count) => throw new NotSupportedException();
    }
}
