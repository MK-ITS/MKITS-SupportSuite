// SPDX-License-Identifier: AGPL-3.0-only
// Copyright (C) MK-ITSolutions and contributors

using Avalonia.Input;

namespace MKITS.SupportSuite.Agent.Linux.Platform;

/// <summary>
/// Clipboard content that its program marks as secret. KDE's clipboard history defined the mark, and the common password
/// managers set it (KeePassXC, Bitwarden, …); a copied password must not go to the supporter by itself.
/// </summary>
internal static class SecretClipboard
{
    internal const string PasswordManagerHint = "x-kde-passwordManagerHint";

    public static bool IsMarked(IReadOnlyList<DataFormat> formats) =>
        formats.Any(f => string.Equals(f.Identifier, PasswordManagerHint, StringComparison.Ordinal));
}
