// SPDX-License-Identifier: AGPL-3.0-only
// Copyright (C) MK-ITSolutions and contributors

using System.Runtime.InteropServices;
using static MKITS.SupportSuite.Agent.Windows.Native.NativeMethods;

namespace MKITS.SupportSuite.Agent.Windows.Platform;

/// <summary>
/// The Windows clipboard for a session window (UI thread only). It is read once per change, not once per second: a read
/// can make the program that owns the text produce it anew. Text that its program excludes from clipboard monitors or
/// from the clipboard history counts as none – that is how password managers mark a copied password.
/// </summary>
internal sealed class WindowsClipboard
{
    /// <summary>Formats whose presence means "not for clipboard monitors".</summary>
    private static readonly uint[] Excluding =
        [RegisterClipboardFormat("ExcludeClipboardContentFromMonitorProcessing"), RegisterClipboardFormat("Clipboard Viewer Ignore")];

    /// <summary>Formats that hold a number: 0 means "not for the history" or "not for other devices".</summary>
    private static readonly uint[] Including =
        [RegisterClipboardFormat("CanIncludeInClipboardHistory"), RegisterClipboardFormat("CanUploadToCloudClipboard")];

    private uint _sequence;
    private bool _wasRead;
    private string? _text;

    /// <summary><c>false</c> if another program holds the clipboard or is just changing it.</summary>
    public bool TryGetText(out string? text)
    {
        text = null;
        var sequence = GetClipboardSequenceNumber();
        if (!_wasRead || sequence != _sequence || sequence == 0)
        {
            _wasRead = false;
            if (!TryRead(out var current) || GetClipboardSequenceNumber() != sequence)
            {
                // Held by another program, or changed meanwhile: the text may be a password whose mark was not there yet
                // when it was checked. The next call reads both anew.
                return false;
            }

            _text = current;
            _sequence = sequence;
            _wasRead = true;
        }

        text = _text;
        return true;
    }

    /// <summary>Waits up to a second while another program holds the clipboard; <c>false</c> if it still does then.</summary>
    public static bool TrySetText(string text)
    {
        try
        {
            if (text.Length == 0)
            {
                Clipboard.Clear();
            }
            else
            {
                Clipboard.SetText(text);
            }

            return true;
        }
        catch (ExternalException)
        {
            return false;
        }
    }

    private static bool TryRead(out string? text)
    {
        text = null;
        try
        {
            if (!Clipboard.ContainsText())
            {
                return true;
            }

            if (IsExcluded() is not { } excluded)
            {
                return false;
            }

            if (excluded)
            {
                return true;
            }

            text = Clipboard.GetText();
            return text.Length > 0; // empty although there is text: locked between the two calls
        }
        catch (ExternalException)
        {
            return false;
        }
    }

    /// <summary><c>null</c> if it cannot be told right now.</summary>
    private static bool? IsExcluded()
    {
        if (Excluding.Any(IsClipboardFormatAvailable))
        {
            return true;
        }

        var numbers = Including.Where(IsClipboardFormatAvailable).ToList();
        if (numbers.Count == 0)
        {
            return false;
        }

        if (!OpenClipboard(0))
        {
            return null;
        }

        try
        {
            return numbers.Any(IsZero);
        }
        finally
        {
            _ = CloseClipboard();
        }
    }

    private static unsafe bool IsZero(uint format)
    {
        var memory = GetClipboardData(format); // belongs to the clipboard: never freed here
        if (memory == 0 || GlobalSize(memory) < sizeof(int))
        {
            return false;
        }

        var value = GlobalLock(memory);
        if (value is null)
        {
            return false;
        }

        try
        {
            return *(int*)value == 0;
        }
        finally
        {
            _ = GlobalUnlock(memory);
        }
    }
}
