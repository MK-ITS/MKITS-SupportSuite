// SPDX-License-Identifier: AGPL-3.0-only
// Copyright (C) MK-ITSolutions and contributors

using System.ComponentModel;
using System.Runtime.InteropServices;
using Microsoft.Win32.SafeHandles;
using MKITS.SupportSuite.Agent.Core.Features;
using static MKITS.SupportSuite.Agent.Windows.Native.ConPtyNative;

namespace MKITS.SupportSuite.Agent.Windows.Platform;

/// <summary>PowerShell and cmd in a pseudo console (ConPTY), with the rights of the current process.</summary>
public sealed class ConPtyShellHost : IShellHost
{
    /// <summary>
    /// The only programs a viewer can start (also used by the helper's elevated shells). With their full paths: Windows
    /// looks for a bare name in the folder of the running program first, and the ad-hoc client runs from the Downloads
    /// folder – any website can put a <c>powershell.exe</c> there.
    /// </summary>
    internal static readonly Dictionary<string, string> CommandLines = new(StringComparer.Ordinal)
    {
        ["powershell"] = $"\"{Path.Combine(Environment.SystemDirectory, "WindowsPowerShell", "v1.0", "powershell.exe")}\" -NoLogo",
        ["cmd"] = $"\"{Path.Combine(Environment.SystemDirectory, "cmd.exe")}\"",
    };

    /// <summary>No shells where Windows has no pseudo console (Server 2016, Windows 10 before 1809): requests are refused.</summary>
    public IReadOnlyList<string> AvailableShells { get; } = ConPtyShell.IsSupported ? ["powershell", "cmd"] : [];

    public IShellProcess Start(string type, int columns, int rows) =>
        CommandLines.TryGetValue(type, out var commandLine)
            ? ConPtyShell.Start(commandLine, columns, rows)
            : throw new InvalidOperationException($"Unknown shell type '{type}'.");
}

/// <summary>One process attached to a pseudo console. Output and input are anonymous pipes.</summary>
internal sealed class ConPtyShell : IShellProcess
{
    private readonly nint _pseudoConsole;
    private readonly SafeProcessHandle _process;
    private readonly FileStream _input;
    private readonly FileStream _output;
    private readonly TaskCompletionSource<int> _exited = new(TaskCreationOptions.RunContinuationsAsynchronously);
    private readonly RegisteredWaitHandle _exitWait;
    private readonly ProcessWaitHandle _waitHandle;
    private int _disposed;
    private readonly Lock _consoleGate = new();
    private bool _consoleClosed;

    private ConPtyShell(nint pseudoConsole, SafeProcessHandle process, FileStream input, FileStream output)
    {
        _pseudoConsole = pseudoConsole;
        _process = process;
        _input = input;
        _output = output;
        _waitHandle = new ProcessWaitHandle(process);
        _exitWait = ThreadPool.RegisterWaitForSingleObject(_waitHandle, (_, _) => OnExited(), null, Timeout.Infinite, executeOnlyOnce: true);
    }

    public Stream Output => _output;

    public Task<int> Exited => _exited.Task;

    /// <summary>The write end of the shell's input (for handing it to another process, ADR-0028).</summary>
    internal SafeHandle InputHandle => _input.SafeFileHandle;

    /// <summary>The read end of the shell's output.</summary>
    internal SafeHandle OutputHandle => _output.SafeFileHandle;

    internal SafeProcessHandle ProcessHandle => _process;

    /// <summary>
    /// Whether Windows has pseudo consoles (Windows 10 1809 / Server 2019 and later). Server 2016 – a supported platform –
    /// has none: calling <c>CreatePseudoConsole</c> there threw <see cref="EntryPointNotFoundException"/>, which nobody
    /// caught, so the terminal neither started nor said so, and two pipes leaked.
    /// </summary>
    internal static bool IsSupported { get; } =
        NativeLibrary.TryLoad("kernel32.dll", out var kernel32) && NativeLibrary.TryGetExport(kernel32, "CreatePseudoConsole", out _);

    public static ConPtyShell Start(string commandLine, int columns, int rows)
    {
        if (!IsSupported)
        {
            throw new PlatformNotSupportedException("Pseudo consoles need Windows 10 1809 / Windows Server 2019 or later.");
        }

        if (!CreatePipe(out var inputRead, out var inputWrite, 0, 0) || !CreatePipe(out var outputRead, out var outputWrite, 0, 0))
        {
            throw new Win32Exception(Marshal.GetLastPInvokeError());
        }

        var size = new Coord { X = (short)columns, Y = (short)rows };
        var result = CreatePseudoConsole(size, inputRead, outputWrite, 0, out var pseudoConsole);
        // The pseudo console holds its own references to these ends.
        inputRead.Dispose();
        outputWrite.Dispose();
        if (result != 0)
        {
            inputWrite.Dispose();
            outputRead.Dispose();
            throw new Win32Exception(result);
        }

        nint attributeSize = 0;
        _ = InitializeProcThreadAttributeList(0, 1, 0, ref attributeSize);
        var attributeList = Marshal.AllocHGlobal(attributeSize);
        try
        {
            if (!InitializeProcThreadAttributeList(attributeList, 1, 0, ref attributeSize)
                || !UpdateProcThreadAttribute(attributeList, 0, ProcThreadAttributePseudoConsole, pseudoConsole, nint.Size, 0, 0))
            {
                throw new Win32Exception(Marshal.GetLastPInvokeError());
            }

            var startupInfo = new StartupInfoEx { AttributeList = attributeList };
            startupInfo.StartupInfo.Cb = Marshal.SizeOf<StartupInfoEx>();

            // Without this, a child would inherit our own (possibly redirected) standard handles and bypass the
            // pseudo console; with the flag and null handles it uses the pseudo console for input and output.
            startupInfo.StartupInfo.Flags = StartfUseStdHandles;

            // CreateProcessW may modify the command line buffer: pass a mutable, NUL-terminated copy.
            var commandBuffer = (commandLine + '\0').ToCharArray();
            if (!CreateProcess(null, commandBuffer, 0, 0, false, ExtendedStartupInfoPresent | CreateUnicodeEnvironment, 0,
                    StartFolder(), ref startupInfo, out var processInfo))
            {
                throw new Win32Exception(Marshal.GetLastPInvokeError());
            }

            _ = CloseHandle(processInfo.Thread);
            return new ConPtyShell(
                pseudoConsole,
                new SafeProcessHandle(processInfo.Process, ownsHandle: true),
                new FileStream(inputWrite, FileAccess.Write, 1),
                new FileStream(outputRead, FileAccess.Read, 1));
        }
        catch
        {
            ClosePseudoConsole(pseudoConsole);
            inputWrite.Dispose();
            outputRead.Dispose();
            throw;
        }
        finally
        {
            DeleteProcThreadAttributeList(attributeList);
            Marshal.FreeHGlobal(attributeList);
        }
    }

    public async Task WriteAsync(ReadOnlyMemory<byte> input, CancellationToken cancellationToken)
    {
        await _input.WriteAsync(input, cancellationToken).ConfigureAwait(false);
        await _input.FlushAsync(cancellationToken).ConfigureAwait(false);
    }

    public void Resize(int columns, int rows)
    {
        lock (_consoleGate)
        {
            if (!_consoleClosed) // closing frees it: resizing after that would use foreign memory
            {
                _ = ResizePseudoConsole(_pseudoConsole, new Coord { X = (short)columns, Y = (short)rows });
            }
        }
    }

    /// <summary>The user's folder, or (<c>null</c>) this program's if it is not there: a network folder while offline.</summary>
    private static string? StartFolder()
    {
        var profile = Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);
        return Directory.Exists(profile) ? profile : null;
    }

    public async ValueTask DisposeAsync()
    {
        if (Interlocked.Exchange(ref _disposed, 1) != 0)
        {
            return;
        }

        if (!_exited.Task.IsCompleted)
        {
            _ = TerminateProcess(_process, 1);
        }

        await _input.DisposeAsync().ConfigureAwait(false);
        await CloseConsoleAsync().ConfigureAwait(false);

        await _output.DisposeAsync().ConfigureAwait(false);
        UnregisterAndWait(_exitWait); // an exit callback may be running: let it finish before the handle goes
        _waitHandle.Dispose();
        _process.Dispose();
    }

    /// <summary>The exit code of an exited process; -1 if it cannot be read (or the handle is already closed).</summary>
    internal static int ExitCode(SafeProcessHandle process)
    {
        try
        {
            return GetExitCodeProcess(process, out var code) ? unchecked((int)code) : -1;
        }
        catch (ObjectDisposedException)
        {
            return -1; // disposed concurrently – the shell is being closed anyway
        }
    }

    /// <summary>
    /// Unregisters an exit wait and waits (briefly) until a callback already running has finished, so the handles it
    /// uses are not disposed under it.
    /// </summary>
    internal static void UnregisterAndWait(RegisteredWaitHandle wait)
    {
        using var finished = new ManualResetEvent(false);
        if (wait.Unregister(finished))
        {
            finished.WaitOne(TimeSpan.FromSeconds(5));
        }
    }

    private void OnExited()
    {
        _exited.TrySetResult(ExitCode(_process));

        // The pseudo console keeps the output pipe open after the shell exited: close it, so readers see the end of
        // the output (and the viewer gets the exit code).
        _ = CloseConsoleAsync();
    }

    /// <summary>
    /// Closes the pseudo console once. ClosePseudoConsole can block until the output pipe is drained (older Windows
    /// builds): it runs in the background and is given up on after a few seconds.
    /// </summary>
    private async Task CloseConsoleAsync()
    {
        lock (_consoleGate)
        {
            if (_consoleClosed)
            {
                return;
            }

            _consoleClosed = true;
        }

        try
        {
            await Task.Run(() => ClosePseudoConsole(_pseudoConsole)).WaitAsync(TimeSpan.FromSeconds(5)).ConfigureAwait(false);
        }
        catch (TimeoutException)
        {
            // the pseudo console is released when the process exits
        }
    }

    /// <summary>Lets the thread pool wait for the process handle.</summary>
    internal sealed class ProcessWaitHandle : WaitHandle
    {
        public ProcessWaitHandle(SafeProcessHandle process)
        {
            var duplicate = new SafeWaitHandle(process.DangerousGetHandle(), ownsHandle: false);
            SafeWaitHandle = duplicate;
        }
    }
}
