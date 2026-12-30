// SPDX-License-Identifier: AGPL-3.0-only
// Copyright (C) MK-ITSolutions and contributors

using System.Text.Json;
using MKITS.SupportSuite.Agent.Core.Devices;

namespace MKITS.SupportSuite.Agent.Linux.Permanent;

/// <summary>
/// Configuration of the installed agent (<c>/etc/mkits-agent/agent.json</c>, mode 0600 in a 0700 folder: root only).
/// There is no DPAPI on Linux: the enrollment token is protected by file permissions and removed once the device is
/// enrolled (ADR-0025). <c>LogLevel</c> (optional: <c>Debug</c>, <c>Information</c>, <c>Warning</c>, …) sets how much
/// goes to the journal; reinstalling keeps it.
/// </summary>
internal sealed record AgentConfig(string ServerUri, string? Token, string? LogLevel = null)
{
    /// <summary>The configuration; <see langword="null"/> when there is none or it is invalid.</summary>
    /// <exception cref="IOException">The file exists but could not be read right now (see <see cref="StoredFile"/>).</exception>
    /// <exception cref="UnauthorizedAccessException">The file exists but may not be read.</exception>
    public static AgentConfig? Load(string path)
    {
        if (StoredFile.ReadIfPresent(path) is not { } bytes)
        {
            return null;
        }

        try
        {
            var config = JsonSerializer.Deserialize<AgentConfig>(bytes);
            return config is not null && ServerAddress.Parse(config.ServerUri) is not null ? config : null;
        }
        catch (JsonException)
        {
            return null;
        }
    }

    /// <summary>Atomic write; folder 0700 and file 0600 (created like that, never readable by others in between).</summary>
    public void Save(string path)
    {
        var folder = Path.GetDirectoryName(Path.GetFullPath(path))!;
        Directory.CreateDirectory(folder, UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute);
        File.SetUnixFileMode(folder, UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute);

        var temp = path + ".tmp";
        var options = new FileStreamOptions
        {
            Mode = FileMode.Create,
            Access = FileAccess.Write,
            Share = FileShare.None,
            UnixCreateMode = UnixFileMode.UserRead | UnixFileMode.UserWrite,
        };
        using (var stream = new FileStream(temp, options))
        {
            stream.Write(JsonSerializer.SerializeToUtf8Bytes(this));
            stream.Flush(flushToDisk: true); // before the rename: a power failure must not leave an empty file
        }

        File.SetUnixFileMode(temp, UnixFileMode.UserRead | UnixFileMode.UserWrite); // an old temp file may have had other bits
        File.Move(temp, path, overwrite: true);
    }
}
