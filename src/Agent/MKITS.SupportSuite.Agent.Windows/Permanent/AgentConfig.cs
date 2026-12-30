// SPDX-License-Identifier: AGPL-3.0-only
// Copyright (C) MK-ITSolutions and contributors

using System.Text;
using System.Text.Json;
using MKITS.SupportSuite.Agent.Core.Devices;
using MKITS.SupportSuite.Agent.Windows.Platform;

namespace MKITS.SupportSuite.Agent.Windows.Permanent;

/// <summary>
/// Configuration of the installed agent (<c>agent.json</c> in the protected data folder). The enrollment token is
/// DPAPI-protected and removed once the device is enrolled. <c>LogLevel</c> (optional: <c>Debug</c>, <c>Information</c>,
/// <c>Warning</c>, …) sets how much the agent log records; reinstalling keeps it.
/// </summary>
internal sealed record AgentConfig(string ServerUri, string? ProtectedToken, string? LogLevel = null)
{
    private const string TokenPurpose = "agent-enrollment-token";

    /// <inheritdoc cref="ServerAddress.Parse"/>
    public static Uri? ParseServer(string? value) => ServerAddress.Parse(value);

    public static AgentConfig Create(Uri server, string? token, string? logLevel = null) =>
        new(server.ToString(), string.IsNullOrEmpty(token) ? null : Convert.ToBase64String(Dpapi.Protect(Encoding.UTF8.GetBytes(token), TokenPurpose)), logLevel);

    /// <summary>Decrypts the token (a method, not a property: it must never be serialized).</summary>
    public string? ReadToken()
    {
        if (ProtectedToken is null)
        {
            return null;
        }

        try
        {
            return Encoding.UTF8.GetString(Dpapi.Unprotect(Convert.FromBase64String(ProtectedToken), TokenPurpose));
        }
        catch (Exception ex) when (ex is FormatException or System.Security.Cryptography.CryptographicException)
        {
            return null;
        }
    }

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
            return config is not null && ParseServer(config.ServerUri) is not null ? config : null;
        }
        catch (JsonException)
        {
            return null;
        }
    }

    public void Save(string path)
    {
        var temp = path + ".tmp";
        using (var stream = new FileStream(temp, FileMode.Create, FileAccess.Write, FileShare.None))
        {
            stream.Write(JsonSerializer.SerializeToUtf8Bytes(this));
            stream.Flush(flushToDisk: true); // before the rename: a power failure must not leave an empty file
        }

        File.Move(temp, path, overwrite: true);
    }
}
