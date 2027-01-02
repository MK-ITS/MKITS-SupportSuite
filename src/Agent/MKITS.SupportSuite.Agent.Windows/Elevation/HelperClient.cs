// SPDX-License-Identifier: AGPL-3.0-only
// Copyright (C) MK-ITSolutions and contributors

using System.ComponentModel;
using System.Diagnostics;
using System.IO.Pipes;
using System.Runtime.InteropServices;
using System.Security.Principal;
using System.Text;
using MKITS.SupportSuite.Agent.Core.Features;
using MKITS.SupportSuite.Common.Protocol.V0;
using MKITS.SupportSuite.Common.Timing;

namespace MKITS.SupportSuite.Agent.Windows.Elevation;

/// <summary>
/// The client's connection to the privileged helper. Implements screen capture and input by forwarding them, so the
/// session can switch to "administrator mode" without reconnecting. If the pipe breaks, <see cref="Disconnected"/> is
/// raised and the client falls back to its own (unprivileged) capture and input.
/// </summary>
internal sealed partial class HelperClient : IScreenSource, IInputInjector, IDisposable
{
    private static readonly TimeSpan MonitorCacheTime = TimeSpan.FromSeconds(2);

    /// <summary>
    /// How long a request may take. A helper that hangs (e.g. in the graphics driver) counts as broken then and is
    /// replaced; waiting for it for ever would stop the service's whole connection, input is handled there.
    /// </summary>
    private static readonly TimeSpan RequestTimeout = TimeSpan.FromSeconds(10);

    private readonly Stream _pipe;
    private readonly SemaphoreSlim _lock = new(1, 1); // one request with a response at a time
    private readonly SemaphoreSlim _writeLock = new(1, 1); // input goes out while a response is awaited
    private List<MonitorDescriptor> _monitors = [];
    private IReadOnlyCollection<VideoCodec>? _streamCodecs;
    private DateTimeOffset _monitorsLoaded; // steady time
    private int _broken;

    private readonly TimeSpan _requestTimeout;

    /// <param name="pipe">The connected pipe (internal for tests).</param>
    /// <param name="requestTimeout">Default <see cref="RequestTimeout"/>.</param>
    internal HelperClient(Stream pipe, TimeSpan? requestTimeout = null)
    {
        _pipe = pipe;
        _requestTimeout = requestTimeout ?? RequestTimeout;
    }

    public event EventHandler? Disconnected;

    /// <summary>The pipe broke; a new helper is needed.</summary>
    public bool IsBroken => Volatile.Read(ref _broken) != 0;

    public static string PipeNameFor(string id) => $"MKITS-Helper-{id}";

    /// <summary>
    /// Shows the UAC prompt (on the customer's screen), lets the elevated copy install the temporary service and connects
    /// to the helper. Returns <c>null</c> if the user declined or anything failed.
    /// </summary>
    public static async Task<HelperClient?> ElevateAsync(CancellationToken cancellationToken)
    {
        var id = Guid.NewGuid().ToString("N");
        var sid = WindowsIdentity.GetCurrent().User?.Value;
        if (sid is null || Environment.ProcessPath is not { } exe)
        {
            return null;
        }

        Process? installer;
        try
        {
            installer = Process.Start(new ProcessStartInfo(exe)
            {
                UseShellExecute = true,
                Verb = "runas",
                // Only hex, digits and a SID – nothing that needs quoting.
                Arguments = string.Create(System.Globalization.CultureInfo.InvariantCulture, $"--elevate {id} {Environment.ProcessId} {sid}"),
            });
        }
        catch (Win32Exception)
        {
            return null; // the user clicked "No" in the UAC prompt, or a policy of this computer forbids the start
        }

        if (installer is null)
        {
            return null;
        }

        using (installer)
        {
            await installer.WaitForExitAsync(cancellationToken).ConfigureAwait(false);
            if (installer.ExitCode != 0)
            {
                return null;
            }
        }

        return await ConnectAsync(PipeNameFor(id), ElevatedSessionConfig.ExecutableFor(id), TimeSpan.FromSeconds(30), cancellationToken).ConfigureAwait(false);
    }

    /// <summary>Connects to a helper whose process must run <paramref name="expectedExecutable"/> (guards against a squatted pipe name).</summary>
    public static async Task<HelperClient?> ConnectAsync(string pipeName, string expectedExecutable, TimeSpan timeout, CancellationToken cancellationToken)
    {
        var pipe = new NamedPipeClientStream(".", pipeName, PipeDirection.InOut, PipeOptions.Asynchronous);
        try
        {
            await pipe.ConnectAsync((int)timeout.TotalMilliseconds, cancellationToken).ConfigureAwait(false);
            if (!ServerIsOurHelper(pipe, expectedExecutable))
            {
                await pipe.DisposeAsync().ConfigureAwait(false);
                return null;
            }

            return new HelperClient(pipe);
        }
        catch (Exception ex) when (ex is TimeoutException or IOException or UnauthorizedAccessException)
        {
            await pipe.DisposeAsync().ConfigureAwait(false);
            return null;
        }
    }

    public IReadOnlyList<MonitorDescriptor> GetMonitors()
    {
        if (TimeProvider.System.GetSteadyTime() - _monitorsLoaded < MonitorCacheTime)
        {
            return _monitors;
        }

        if (_monitors.Count > 0 && _lock.CurrentCount == 0)
        {
            return _monitors; // a picture is on its way: a mouse movement does not wait for it just to hear the same again
        }

        var response = Request(HelperProtocol.Build(HelperRequest.GetMonitors));
        if (response is null)
        {
            return _monitors;
        }

        using var reader = new BinaryReader(new MemoryStream(response), Encoding.UTF8);
        _ = reader.ReadByte();
        var count = Math.Clamp(reader.ReadInt32(), 0, 32);
        var monitors = new List<MonitorDescriptor>(count);
        for (var i = 0; i < count; i++)
        {
            monitors.Add(new MonitorDescriptor(reader.ReadUInt32(), reader.ReadString(), reader.ReadInt32(), reader.ReadInt32(), reader.ReadInt32(), reader.ReadInt32(), reader.ReadBoolean()));
        }

        _monitors = monitors;
        _monitorsLoaded = TimeProvider.System.GetSteadyTime();
        return monitors;
    }

    public EncodedFrame? Capture(uint monitorId, int quality, CancellationToken cancellationToken) =>
        ReadFrame(Request(HelperProtocol.Build(HelperRequest.Capture, w =>
        {
            w.Write(monitorId);
            w.Write(quality);
        })));

    /// <summary>What the helper can stream (asked once per helper; empty while it cannot be reached).</summary>
    public IReadOnlyCollection<VideoCodec> StreamCodecs
    {
        get
        {
            if (_streamCodecs is { } known)
            {
                return known;
            }

            var response = Request(HelperProtocol.Build(HelperRequest.StreamCodecs));
            if (response is null)
            {
                return [];
            }

            using var reader = new BinaryReader(new MemoryStream(response));
            _ = reader.ReadByte();
            var count = Math.Clamp(reader.ReadInt32(), 0, 8);
            var codecs = new List<VideoCodec>(count);
            for (var i = 0; i < count; i++)
            {
                codecs.Add((VideoCodec)reader.ReadInt32());
            }

            return _streamCodecs = codecs;
        }
    }

    public EncodedFrame? CaptureStream(uint monitorId, string streamKey, VideoCodec codec, int quality, bool keyframe, CancellationToken cancellationToken) =>
        ReadFrame(Request(HelperProtocol.Build(HelperRequest.CaptureStream, w =>
        {
            w.Write(monitorId);
            w.Write(streamKey);
            w.Write((int)codec);
            w.Write(quality);
            w.Write(keyframe);
        })));

    public void ReleaseStream(string streamKey) => Send(HelperProtocol.Build(HelperRequest.ReleaseStream, w => w.Write(streamKey)));

    public void MovePointer(int x, int y) => Send(HelperProtocol.Build(HelperRequest.MovePointer, w =>
    {
        w.Write(x);
        w.Write(y);
    }));

    public void SetButton(PointerButtons button, bool down) => Send(HelperProtocol.Build(HelperRequest.SetButton, w =>
    {
        w.Write((int)button);
        w.Write(down);
    }));

    public void Wheel(int deltaX, int deltaY) => Send(HelperProtocol.Build(HelperRequest.Wheel, w =>
    {
        w.Write(deltaX);
        w.Write(deltaY);
    }));

    public void Key(string code, bool down) => Send(HelperProtocol.Build(HelperRequest.Key, w =>
    {
        w.Write(code);
        w.Write(down);
    }));

    public void Text(string text) => Send(HelperProtocol.Build(HelperRequest.Text, w => w.Write(text)));

    public void Special(SpecialKeyKind kind) => Send(HelperProtocol.Build(HelperRequest.Special, w => w.Write((int)kind)));

    /// <summary>Starts an elevated shell in the helper (ADR-0028); <c>null</c> if the helper refused or is gone.</summary>
    public HelperShellProcess? StartShell(string type, int columns, int rows)
    {
        var response = Request(HelperProtocol.Build(HelperRequest.ShellStart, w =>
        {
            w.Write(type);
            w.Write(columns);
            w.Write(rows);
        }));
        if (response is null)
        {
            return null;
        }

        using var reader = new BinaryReader(new MemoryStream(response));
        try
        {
            _ = reader.ReadByte();
            return reader.ReadBoolean()
                ? new HelperShellProcess(this, new HelperShellHandles(reader.ReadInt32(), reader.ReadInt64(), reader.ReadInt64(), reader.ReadInt64()))
                : null;
        }
        catch (EndOfStreamException)
        {
            return null;
        }
    }

    public void ResizeShell(int id, int columns, int rows) => Send(HelperProtocol.Build(HelperRequest.ShellResize, w =>
    {
        w.Write(id);
        w.Write(columns);
        w.Write(rows);
    }));

    public void CloseShell(int id) => Send(HelperProtocol.Build(HelperRequest.ShellClose, w => w.Write(id)));

    /// <summary>Ends administrator mode: the helper exits and the service removes itself.</summary>
    public void Shutdown() => Send(HelperProtocol.Build(HelperRequest.Shutdown));

    public void Dispose()
    {
        _pipe.Dispose();
        _lock.Dispose();
        _writeLock.Dispose();
    }

    private static EncodedFrame? ReadFrame(byte[]? response)
    {
        if (response is null)
        {
            return null;
        }

        var stream = new MemoryStream(response);
        using var reader = new BinaryReader(stream);
        try
        {
            _ = reader.ReadByte();
            if (!reader.ReadBoolean())
            {
                return null;
            }

            var codec = (VideoCodec)reader.ReadInt32();
            var width = reader.ReadInt32();
            var height = reader.ReadInt32();
            var keyframe = reader.ReadBoolean();
            var length = reader.ReadInt32();
            if (length < 0 || length != stream.Length - stream.Position)
            {
                return null; // malformed: never allocate what the message does not contain
            }

            return new EncodedFrame(codec, width, height, reader.ReadBytes(length), keyframe);
        }
        catch (EndOfStreamException)
        {
            return null;
        }
    }

    private void Send(byte[] message)
    {
        if (Volatile.Read(ref _broken) != 0)
        {
            return;
        }

        try
        {
            using var limit = new CancellationTokenSource(_requestTimeout);
            Write(message, limit.Token);
        }
        catch (Exception ex) when (IsBreak(ex))
        {
            Break();
        }
    }

    private void Write(byte[] message, CancellationToken cancellationToken)
    {
        _writeLock.Wait(cancellationToken);
        try
        {
            HelperProtocol.WriteAsync(_pipe, message, cancellationToken).GetAwaiter().GetResult();
        }
        finally
        {
            _writeLock.Release();
        }
    }

    private static bool IsBreak(Exception ex) =>
        ex is IOException or ObjectDisposedException or InvalidDataException or EndOfStreamException or OperationCanceledException;

    private byte[]? Request(byte[] message)
    {
        if (Volatile.Read(ref _broken) != 0)
        {
            return null;
        }

        _lock.Wait();
        try
        {
            if (Volatile.Read(ref _broken) != 0)
            {
                return null; // broke while this request waited for its turn
            }

            using var limit = new CancellationTokenSource(_requestTimeout);
            Write(message, limit.Token);
            return HelperProtocol.ReadAsync(_pipe, limit.Token).GetAwaiter().GetResult() ?? Break();
        }
        catch (Exception ex) when (IsBreak(ex))
        {
            return Break();
        }
        finally
        {
            _lock.Release();
        }
    }

    private byte[]? Break()
    {
        if (Interlocked.Exchange(ref _broken, 1) == 0)
        {
            _pipe.Dispose(); // half a message may be under way; a helper that only hung sees the end and exits
            Disconnected?.Invoke(this, EventArgs.Empty);
        }

        return null;
    }

    /// <summary>The pipe server must be the helper EXE from the protected folder (guards against a squatted pipe name).</summary>
    internal static bool ServerIsOurHelper(NamedPipeClientStream pipe, string expectedExecutable)
    {
        if (!GetNamedPipeServerProcessId(pipe.SafePipeHandle, out var serverPid))
        {
            return false;
        }

        var process = OpenProcess(0x1000 /* PROCESS_QUERY_LIMITED_INFORMATION */, false, serverPid);
        if (process == 0)
        {
            return false;
        }

        try
        {
            var buffer = new char[1024];
            var length = buffer.Length;
            return QueryFullProcessImageName(process, 0, buffer, ref length)
                && string.Equals(new string(buffer, 0, length), expectedExecutable, StringComparison.OrdinalIgnoreCase);
        }
        finally
        {
            _ = Native.ConPtyNative.CloseHandle(process);
        }
    }

    [LibraryImport("kernel32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static partial bool GetNamedPipeServerProcessId(Microsoft.Win32.SafeHandles.SafePipeHandle pipe, out uint serverProcessId);

    [LibraryImport("kernel32.dll", SetLastError = true)]
    private static partial nint OpenProcess(uint desiredAccess, [MarshalAs(UnmanagedType.Bool)] bool inheritHandle, uint processId);

    [LibraryImport("kernel32.dll", EntryPoint = "QueryFullProcessImageNameW", SetLastError = true, StringMarshalling = StringMarshalling.Utf16)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static partial bool QueryFullProcessImageName(nint process, uint flags, [Out] char[] buffer, ref int size);
}
