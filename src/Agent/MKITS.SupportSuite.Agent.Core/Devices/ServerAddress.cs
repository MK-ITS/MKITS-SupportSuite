// SPDX-License-Identifier: AGPL-3.0-only
// Copyright (C) MK-ITSolutions and contributors

using System.Reflection;

namespace MKITS.SupportSuite.Agent.Core.Devices;

/// <summary>
/// The servers an agent may connect to: https only (plain http just for <c>localhost</c>, development) and – in a build
/// made with <c>-p:MkitsAllowedServers=host1,host2</c> – only those hosts. The list is assembly metadata of the signed
/// executable, so a renamed client file, a shortcut with <c>--server</c> or an install command cannot point a signed
/// build at somebody else's server and lend it the publisher's name (ADR-0019).
/// </summary>
public static class ServerAddress
{
    /// <summary>Assembly metadata key that carries the allowed hosts (separated by commas, semicolons or spaces).</summary>
    public const string AllowedServersKey = "MkitsAllowedServers";

    /// <summary>Hosts this build may connect to; empty: any host.</summary>
    public static IReadOnlyList<string> AllowedHosts { get; } = ReadAllowedHosts(Assembly.GetEntryAssembly());

    /// <summary>
    /// Accepts permitted server URLs (<see cref="IsPermitted(Uri)"/>). Returns the normalized base address or <c>null</c>.
    /// </summary>
    public static Uri? Parse(string? value) => Parse(value, AllowedHosts);

    /// <summary>https (http only for loopback) and, if this build lists allowed hosts, one of them.</summary>
    public static bool IsPermitted(Uri server) => IsPermitted(server, AllowedHosts);

    internal static Uri? Parse(string? value, IReadOnlyList<string> allowedHosts)
    {
        if (!Uri.TryCreate(value?.Trim(), UriKind.Absolute, out var uri) || !string.IsNullOrEmpty(uri.UserInfo))
        {
            return null;
        }

        return IsPermitted(uri, allowedHosts) ? new Uri(uri.GetLeftPart(UriPartial.Authority) + "/") : null;
    }

    internal static bool IsPermitted(Uri server, IReadOnlyList<string> allowedHosts)
    {
        ArgumentNullException.ThrowIfNull(server);
        var secure = server.Scheme == Uri.UriSchemeHttps || (server.Scheme == Uri.UriSchemeHttp && server.IsLoopback);
        return secure && (allowedHosts.Count == 0 || allowedHosts.Contains(server.IdnHost, StringComparer.OrdinalIgnoreCase));
    }

    internal static IReadOnlyList<string> ReadAllowedHosts(Assembly? assembly) =>
        assembly?.GetCustomAttributes<AssemblyMetadataAttribute>().FirstOrDefault(m => m.Key == AllowedServersKey)?.Value is { } value
            ? value.Split([',', ';', ' '], StringSplitOptions.TrimEntries | StringSplitOptions.RemoveEmptyEntries)
            : [];
}
