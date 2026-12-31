// SPDX-License-Identifier: AGPL-3.0-only
// Copyright (C) MK-ITSolutions and contributors

using MKITS.SupportSuite.Agent.Core.Sessions;
using MKITS.SupportSuite.Common.Protocol.V0;

namespace MKITS.SupportSuite.Agent.Core.Features;

/// <summary>Platform clipboard (text only; files go through file transfer).</summary>
public interface IClipboard
{
    /// <summary>
    /// <c>false</c> if it cannot be read right now (another program holds it). <c>null</c> for no text, and for text that
    /// its program marked as not meant for others (password managers do).
    /// </summary>
    bool TryGetText(out string? text);

    /// <summary><c>false</c> if it cannot be written right now. Must not block the caller.</summary>
    Task<bool> SetTextAsync(string text);
}

/// <summary>
/// Synchronizes clipboard text both ways: text from a viewer is placed on the local clipboard; local changes
/// (polled with <see cref="PollAsync"/>) are sent to all ready viewers. Only changes: what was there before a supporter
/// connected or wrote to it is never sent, also when the clipboard is locked at that moment – the first content that
/// can be read then only counts as the starting point. So text that just arrived is not echoed back either.
/// </summary>
public sealed class ClipboardHandler(IClipboard clipboard, TimeSpan? retryDelay = null) : ISessionChannelHandler
{
    /// <summary>Protocol limit (docs/protocol.md §5).</summary>
    internal const int MaxTextLength = 1024 * 1024;

    /// <summary>How often a text from a viewer is tried while another program holds the clipboard.</summary>
    internal const int SetAttempts = 4;

    /// <summary>A window that is closing may never write; changes would be held back for ever.</summary>
    private static readonly TimeSpan WriteTimeout = TimeSpan.FromSeconds(10);

    private readonly TimeSpan _retryDelay = retryDelay ?? TimeSpan.FromMilliseconds(500);
    private readonly Lock _lock = new();
    private string? _lastKnown;

    /// <summary><see cref="_lastKnown"/> is what the clipboard held; <c>false</c>: the next content is only noted.</summary>
    private bool _known;

    /// <summary>
    /// The newest text from a viewer, and whether it is being written. One at a time: an older write that takes longer
    /// must not end up on top of a newer text.
    /// </summary>
    private string _toWrite = string.Empty;
    private bool _writing;

    /// <summary>Whether a viewer's text is still being written (for tests).</summary>
    internal bool IsWriting
    {
        get
        {
            lock (_lock)
            {
                return _writing;
            }
        }
    }

    /// <summary>Counts the texts from viewers.</summary>
    private int _version;

    public Task HandleAsync(ISessionContext context, string viewerId, SessionPayload payload, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(payload);

        if (payload.BodyCase != SessionPayload.BodyOneofCase.ClipboardText || payload.ClipboardText.Text.Length > MaxTextLength)
        {
            return Task.CompletedTask;
        }

        lock (_lock)
        {
            _toWrite = payload.ClipboardText.Text;
            _version++;
            if (_writing)
            {
                return Task.CompletedTask; // the write in progress goes on with this one
            }

            _writing = true;
        }

        _ = WriteNewestAsync(); // the receive loop does not wait for the clipboard
        return Task.CompletedTask;
    }

    /// <summary>Checks the local clipboard and sends a changed text to all viewers. Call about once per second.</summary>
    public async Task PollAsync(ISessionContext context, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(context);

        int version;
        lock (_lock)
        {
            if (_writing)
            {
                return;
            }

            version = _version;
        }

        // Never call the platform clipboard while holding the lock: implementations may marshal to a UI thread
        // that is itself waiting for the lock (this runs on a UI timer on Windows).
        if (!clipboard.TryGetText(out var text))
        {
            return;
        }

        lock (_lock)
        {
            if (_writing || version != _version)
            {
                return; // read before a viewer's text arrived
            }

            var changed = _known && !string.Equals(text, _lastKnown, StringComparison.Ordinal);
            _known = true;
            _lastKnown = text;
            if (!changed || string.IsNullOrEmpty(text) || text.Length > MaxTextLength)
            {
                return;
            }
        }

        await context.SendAsync(null, new SessionPayload { ClipboardText = new ClipboardText { Text = text } }, cancellationToken).ConfigureAwait(false);
    }

    private async Task WriteNewestAsync()
    {
        while (true)
        {
            string text;
            int version;
            lock (_lock)
            {
                text = _toWrite;
                version = _version;
            }

            await WriteAsync(text, version).ConfigureAwait(false);
            lock (_lock)
            {
                if (version == _version)
                {
                    _writing = false;
                    _known = false; // now the viewer's text, or – if it could not be written – still the user's own
                    return;
                }
            }
        }
    }

    /// <summary>Tries a few times, unless a newer text has arrived.</summary>
    private async Task WriteAsync(string text, int version)
    {
        try
        {
            for (var attempt = 1; attempt <= SetAttempts && Volatile.Read(ref _version) == version; attempt++)
            {
                if (await clipboard.SetTextAsync(text).WaitAsync(WriteTimeout).ConfigureAwait(false))
                {
                    return;
                }

                await Task.Delay(_retryDelay).ConfigureAwait(false);
            }
        }
        catch (Exception)
        {
            // the window is closing, or the platform's clipboard failed
        }
    }
}
