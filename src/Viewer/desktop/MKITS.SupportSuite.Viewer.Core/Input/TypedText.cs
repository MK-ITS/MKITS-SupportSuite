// SPDX-License-Identifier: AGPL-3.0-only
// Copyright (C) MK-ITSolutions and contributors

namespace MKITS.SupportSuite.Viewer.Core.Input;

/// <summary>
/// Clipboard text typed key by key on the remote computer (<c>KeyEvent.text_mode</c>) – for login screens and
/// administrator prompts that take no pasted text. The same rules as the browser viewer's <c>typeableText</c>.
/// </summary>
public static class TypedText
{
    /// <summary>Most characters typed in one go: the agents type at most 4096 (<c>InputHandler.MaxTextLength</c>).</summary>
    public const int MaxLength = 4096;

    /// <summary>
    /// Line ends as <c>\n</c>, without the line break a copied password or line often ends with – typed, it would press
    /// Enter and submit a half-filled form.
    /// </summary>
    public static string Prepare(string text)
    {
        ArgumentNullException.ThrowIfNull(text);
        return text.Replace("\r\n", "\n", StringComparison.Ordinal).Replace('\r', '\n').TrimEnd('\n');
    }
}
