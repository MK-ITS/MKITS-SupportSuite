// SPDX-License-Identifier: AGPL-3.0-only
// Copyright (C) MK-ITSolutions and contributors

using static MKITS.SupportSuite.Agent.Windows.Native.ServiceNative;

namespace MKITS.SupportSuite.Agent.Windows.Elevation;

/// <summary>
/// One thread that owns no windows, so it may switch desktops (<c>SetThreadDesktop</c>) to follow the input desktop
/// (Default ↔ Winlogon) before every capture or injection.
/// </summary>
internal sealed class DesktopThread : IDisposable
{
    private readonly System.Collections.Concurrent.BlockingCollection<Action> _work = [];
    private readonly Thread _thread;
    private nint _desktop;

    public DesktopThread(ApartmentState apartment = ApartmentState.STA)
    {
        _thread = new Thread(() =>
        {
            foreach (var action in _work.GetConsumingEnumerable())
            {
                action();
            }
        })
        { IsBackground = true, Name = "MKITS desktop" };
        _thread.SetApartmentState(apartment);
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
        if (desktop != 0)
        {
            _ = SwitchTo(desktop);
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
