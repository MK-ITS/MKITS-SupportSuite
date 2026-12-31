// SPDX-License-Identifier: AGPL-3.0-only
// Copyright (C) MK-ITSolutions and contributors

using MKITS.SupportSuite.Agent.Windows.Permanent;
using static MKITS.SupportSuite.Agent.Windows.Native.ServiceNative;

namespace MKITS.SupportSuite.Agent.Windows.Elevation;

/// <summary>
/// One thread that owns no windows, so it may switch desktops (<c>SetThreadDesktop</c>) to follow the input desktop
/// (Default ↔ Winlogon) before every capture or injection.
/// </summary>
/// <remarks>
/// It must stay in the multithreaded apartment: COM gives an STA thread a hidden window with the first capture, and from
/// then on Windows refuses to switch its desktop – UAC prompts and the lock screen were never shown.
/// </remarks>
internal sealed class DesktopThread : IDisposable
{
    private readonly System.Collections.Concurrent.BlockingCollection<Action> _work = [];
    private readonly Thread _thread;
    private nint _desktop;
    private bool _refusalLogged;

    public DesktopThread()
    {
        _thread = new Thread(() =>
        {
            foreach (var action in _work.GetConsumingEnumerable())
            {
                action();
            }
        })
        { IsBackground = true, Name = "MKITS desktop" };
        _thread.SetApartmentState(ApartmentState.MTA);
        _thread.Start();
    }

    public Task<T> InvokeAsync<T>(Func<T> func)
    {
        var result = new TaskCompletionSource<T>(TaskCreationOptions.RunContinuationsAsynchronously);
        _work.Add(() =>
        {
            try
            {
                result.SetResult(func());
            }
            catch (Exception ex)
            {
                result.SetException(ex);
            }
        });
        return result.Task;
    }

    /// <summary>Attaches the thread (call it there) to the desktop that currently receives input.</summary>
    public void FollowInputDesktop()
    {
        var desktop = OpenInputDesktop(0, false, MaximumAllowed);
        if (desktop != 0 && !SwitchTo(desktop) && !_refusalLogged)
        {
            _refusalLogged = true;
            AgentLog.Write("Windows refuses to switch the helper's desktop: UAC prompts and the lock screen cannot be shown");
        }
    }

    /// <summary>Attaches the thread (call it there) to a desktop and takes the handle over; <c>false</c> if Windows refuses.</summary>
    internal bool SwitchTo(nint desktop)
    {
        if (!SetThreadDesktop(desktop))
        {
            _ = CloseDesktop(desktop);
            return false;
        }

        if (_desktop != 0)
        {
            _ = CloseDesktop(_desktop);
        }

        _desktop = desktop;
        return true;
    }

    public void Dispose()
    {
        _work.CompleteAdding();
        _thread.Join(TimeSpan.FromSeconds(5));
        _work.Dispose();
    }
}
