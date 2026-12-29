// SPDX-License-Identifier: AGPL-3.0-only
// Copyright (C) MK-ITSolutions and contributors

using MKITS.SupportSuite.Server.Infrastructure.Configuration;

namespace MKITS.SupportSuite.Server.Features.Downloads;

/// <summary>Platforms an ad-hoc client can be downloaded for.</summary>
public enum ClientPlatform
{
    WindowsX64,
    LinuxX64,
    LinuxArm64,
    Android,
}

/// <summary>Where a client package lives and how it is named on download.</summary>
public sealed record ClientPackage(ClientPlatform Platform, string RelativePath, string Extension, bool CodeInFileName);

/// <summary>A package that is actually present on this server.</summary>
public sealed record AvailableClient(ClientPackage Package, string FullPath, long SizeBytes);

/// <summary>A signed agent update next to a package: <c>&lt;file&gt;.manifest.json</c> and <c>&lt;file&gt;.manifest.sig</c> (ADR-0023).</summary>
public sealed record AgentUpdate(string FilePath, byte[] Manifest, string Signature);

/// <summary>
/// The ad-hoc client packages offered on the portal. Packages are looked up in <c>/data/agents</c> first
/// (operator-provided, e.g. a newer or self-built version) and then in the <c>agents</c> folder of the
/// application (bundled with the image once releases exist). Layout:
/// <c>windows-x64/MKITS-Support.exe</c>, <c>linux-x64/MKITS-Support.AppImage</c>,
/// <c>linux-arm64/MKITS-Support.AppImage</c>, <c>android/MKITS-Support.apk</c>; the desktop viewer as
/// <c>MKITS-Viewer.exe</c> / <c>MKITS-Viewer.AppImage</c> in the same folders.
/// </summary>
public sealed class ClientCatalog(DataDirectory dataDirectory, IHostEnvironment environment)
{
    public static readonly IReadOnlyList<ClientPackage> Packages =
    [
        new(ClientPlatform.WindowsX64, Path.Combine("windows-x64", "MKITS-Support.exe"), ".exe", CodeInFileName: true),
        new(ClientPlatform.LinuxX64, Path.Combine("linux-x64", "MKITS-Support.AppImage"), ".AppImage", CodeInFileName: true),
        new(ClientPlatform.LinuxArm64, Path.Combine("linux-arm64", "MKITS-Support.AppImage"), ".AppImage", CodeInFileName: true),

        // The Android app asks for the code (an APK's name is not visible to the app after installation).
        new(ClientPlatform.Android, Path.Combine("android", "MKITS-Support.apk"), ".apk", CodeInFileName: false),
    ];

    /// <summary>The installed Linux agent (Debian package, ADR-0025) – for Admins, not offered on the portal.</summary>
    public static readonly string LinuxAgentPackage = Path.Combine("linux-x64", "mkits-agent_amd64.deb");

    /// <summary>The installed Linux agent for 64-bit ARM (e.g. Raspberry Pi OS 64-bit, ARM servers).</summary>
    public static readonly string LinuxArm64AgentPackage = Path.Combine("linux-arm64", "mkits-agent_arm64.deb");

    /// <summary>
    /// The supporters' desktop viewer (ADR-0032) per platform – downloaded from the session list, not from the portal –
    /// and the file name it gets on download.
    /// </summary>
    public static readonly IReadOnlyDictionary<ClientPlatform, (string RelativePath, string FileName)> ViewerPackages =
        new Dictionary<ClientPlatform, (string, string)>
        {
            [ClientPlatform.WindowsX64] = (Path.Combine("windows-x64", "MKITS-Viewer.exe"), "MKITS-Viewer.exe"),
            [ClientPlatform.LinuxX64] = (Path.Combine("linux-x64", "MKITS-Viewer.AppImage"), "MKITS-Viewer-x86_64.AppImage"),
            [ClientPlatform.LinuxArm64] = (Path.Combine("linux-arm64", "MKITS-Viewer.AppImage"), "MKITS-Viewer-aarch64.AppImage"),
        };

    /// <summary>Directories searched in order.</summary>
    public IReadOnlyList<string> SearchPaths => [dataDirectory.AgentsPath, Path.Combine(environment.ContentRootPath, "agents")];

    /// <summary>Packages present on disk (checked on every call – files may be replaced while running).</summary>
    public IReadOnlyList<AvailableClient> GetAvailable() =>
        Packages.Select(Find).Where(c => c is not null).Select(c => c!).ToList();

    public AvailableClient? Get(ClientPlatform platform) =>
        Packages.Where(p => p.Platform == platform).Select(Find).FirstOrDefault();

    /// <summary>
    /// Update channels of installed agents (the name in <c>/api/agent-updates/{channel}</c> and in the signed manifest)
    /// and the package each one serves: the Windows EXE, and the Linux Debian package (the AppImage is ad-hoc only).
    /// </summary>
    public static readonly IReadOnlyDictionary<string, string> UpdateChannels = new Dictionary<string, string>(StringComparer.Ordinal)
    {
        ["windows-x64"] = Path.Combine("windows-x64", "MKITS-Support.exe"),
        ["linux-x64-deb"] = LinuxAgentPackage,
        ["linux-arm64-deb"] = LinuxArm64AgentPackage,
    };

    /// <summary>
    /// The signed update of a channel: only if manifest and signature sit next to the package that is actually served
    /// (an operator-provided file without them disables updates instead of mixing files of different builds).
    /// The server never checks the signature itself – agents do, with the release key compiled into them.
    /// </summary>
    public AgentUpdate? GetUpdate(string? channel)
    {
        if (channel is null || !UpdateChannels.TryGetValue(channel, out var relativePath) || FindFile(relativePath) is not { } package)
        {
            return null;
        }

        var manifest = package.FullName + ".manifest.json";
        var signature = package.FullName + ".manifest.sig";
        if (!File.Exists(manifest) || !File.Exists(signature) || new FileInfo(manifest).Length > 4096 || new FileInfo(signature).Length > 1024)
        {
            return null;
        }

        return new AgentUpdate(package.FullName, File.ReadAllBytes(manifest), File.ReadAllText(signature).Trim());
    }

    /// <summary>Desktop viewer packages present on this server (checked on every call).</summary>
    public IReadOnlyList<ClientPlatform> GetAvailableViewers() =>
        ViewerPackages.Where(p => FindFile(p.Value.RelativePath) is not null).Select(p => p.Key).ToList();

    /// <summary>A non-empty file below the search paths (first match wins), e.g. <see cref="LinuxAgentPackage"/>.</summary>
    public FileInfo? FindFile(string relativePath)
    {
        foreach (var root in SearchPaths)
        {
            var file = new FileInfo(Path.Combine(root, relativePath));
            if (file.Exists && file.Length > 0)
            {
                return file;
            }
        }

        return null;
    }

    private AvailableClient? Find(ClientPackage package) =>
        FindFile(package.RelativePath) is { } file ? new AvailableClient(package, file.FullName, file.Length) : null;
}

/// <summary>Guesses the visitor's platform from the User-Agent (only used to highlight the right download).</summary>
public static class PlatformDetector
{
    /// <summary>
    /// The client hint for the CPU architecture. Chrome-based browsers report <c>Linux x86_64</c> in the User-Agent on
    /// every Linux computer (frozen since the User-Agent reduction) – a Raspberry Pi was recommended the x86-64 client,
    /// which does not start there. They send the real architecture in this header once a page asks for it with
    /// <c>Accept-CH</c> (the portal page does).
    /// </summary>
    public const string ArchitectureHint = "Sec-CH-UA-Arch";

    /// <param name="userAgent">The User-Agent header.</param>
    /// <param name="architectureHint">The <see cref="ArchitectureHint"/> header, if the browser sent it (e.g. <c>"arm"</c>).</param>
    public static ClientPlatform? FromUserAgent(string? userAgent, string? architectureHint = null)
    {
        if (string.IsNullOrEmpty(userAgent))
        {
            return null;
        }

        if (userAgent.Contains("Android", StringComparison.OrdinalIgnoreCase))
        {
            return ClientPlatform.Android;
        }

        if (userAgent.Contains("Windows", StringComparison.OrdinalIgnoreCase))
        {
            return ClientPlatform.WindowsX64;
        }

        if (userAgent.Contains("Linux", StringComparison.OrdinalIgnoreCase) || userAgent.Contains("X11", StringComparison.OrdinalIgnoreCase))
        {
            // The hint wins: the User-Agent's architecture may be frozen (see ArchitectureHint).
            switch (architectureHint?.Trim().Trim('"').ToUpperInvariant())
            {
                case "ARM":
                    return ClientPlatform.LinuxArm64;
                case "X86":
                    return ClientPlatform.LinuxX64;
            }

            return userAgent.Contains("aarch64", StringComparison.OrdinalIgnoreCase) || userAgent.Contains("arm64", StringComparison.OrdinalIgnoreCase)
                ? ClientPlatform.LinuxArm64
                : ClientPlatform.LinuxX64;
        }

        return null; // macOS, iOS, … are not supported
    }
}
