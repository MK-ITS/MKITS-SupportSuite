// SPDX-License-Identifier: AGPL-3.0-only
// Copyright (C) MK-ITSolutions and contributors

using System.Text.Json;

namespace MKITS.SupportSuite.Viewer.Core.Trust;

/// <summary>
/// Servers the user agreed to connect to (ADR-0032: trust on first use). A launch link can come from a hostile page or
/// mail, so the viewer asks before it connects to a server that is not in this list. One JSON file per user; an
/// unreadable or tampered file simply means "nothing trusted yet".
/// </summary>
public sealed class TrustedServerStore(string filePath)
{
    /// <summary>More entries are not kept (the oldest are dropped).</summary>
    internal const int MaxEntries = 100;

    private const long MaxFileSize = 64 * 1024;

    private readonly Lock _lock = new();

    /// <summary>The default location: <c>%APPDATA%\MKITS\Viewer</c> or <c>~/.config/MKITS/Viewer</c>.</summary>
    public static string DefaultPath =>
        Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData), "MKITS", "Viewer", "trusted-servers.json");

    /// <summary><c>true</c> if the user trusted <paramref name="server"/> (compared by origin).</summary>
    public bool IsTrusted(Uri server)
    {
        ArgumentNullException.ThrowIfNull(server);

        var origin = Origin(server);
        lock (_lock)
        {
            return Load().Contains(origin, StringComparer.OrdinalIgnoreCase);
        }
    }

    /// <summary>Remembers <paramref name="server"/> as trusted. Best effort: a failed write only means the user is asked again.</summary>
    public void Trust(Uri server)
    {
        ArgumentNullException.ThrowIfNull(server);

        var origin = Origin(server);
        lock (_lock)
        {
            var entries = Load().Where(e => !string.Equals(e, origin, StringComparison.OrdinalIgnoreCase)).ToList();
            entries.Add(origin);
            if (entries.Count > MaxEntries)
            {
                entries.RemoveRange(0, entries.Count - MaxEntries);
            }

            try
            {
                Directory.CreateDirectory(Path.GetDirectoryName(Path.GetFullPath(filePath))!);
                var temporary = filePath + ".tmp";
                File.WriteAllText(temporary, JsonSerializer.Serialize(entries));
                File.Move(temporary, filePath, overwrite: true);
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                // not remembered – asked again next time
            }
        }
    }

    private static string Origin(Uri server) => server.GetLeftPart(UriPartial.Authority); // Uri lower-cases scheme and host

    private List<string> Load()
    {
        try
        {
            var file = new FileInfo(filePath);
            if (!file.Exists || file.Length > MaxFileSize)
            {
                return [];
            }

            var entries = JsonSerializer.Deserialize<List<string>>(File.ReadAllText(filePath));
            return entries?.Where(e => !string.IsNullOrEmpty(e)).ToList() ?? [];
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or JsonException)
        {
            return [];
        }
    }
}
