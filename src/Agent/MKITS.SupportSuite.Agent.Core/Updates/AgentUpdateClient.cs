// SPDX-License-Identifier: AGPL-3.0-only
// Copyright (C) MK-ITSolutions and contributors

using System.Net.Http.Json;
using System.Security.Cryptography;
using System.Text.Json.Serialization;

namespace MKITS.SupportSuite.Agent.Core.Updates;

/// <summary>What the server returns for <c>GET /api/agent-updates/{platform}</c>: manifest and signature, base64.</summary>
public sealed record UpdateOffer(
    [property: JsonPropertyName("manifest")] string Manifest,
    [property: JsonPropertyName("signature")] string Signature);

/// <summary>
/// Asks the server for a newer agent build and downloads it (ADR-0023). Trust comes only from the release key compiled
/// into this agent – never from the server: a manifest that is not signed by that key, is for another platform or is
/// not newer than <c>currentBuild</c> is ignored, and the file must match the signed SHA-256 and size.
/// </summary>
public sealed class AgentUpdateClient(HttpClient http, Uri serverUri, string platform, long currentBuild, byte[]? trustedKey)
{
    /// <summary>
    /// A download that receives nothing for this long is given up. <see cref="HttpClient.Timeout"/> ends when the headers
    /// have arrived; a server or proxy that then stops sending would hold the updater forever. A slow download that keeps
    /// receiving goes on: after a server update a whole fleet downloads at once, and on a small uplink one download can
    /// take long – a fixed limit for the whole file made every one of them fail.
    /// </summary>
    public TimeSpan StallTimeout { get; init; } = TimeSpan.FromMinutes(2);

    /// <summary>Upper bound for a whole download, also one that trickles (2 hours).</summary>
    public TimeSpan DownloadTimeout { get; init; } = TimeSpan.FromHours(2);

    /// <summary>Whether this build can update itself at all (release key present, not a local build).</summary>
    public bool Enabled => trustedKey is not null && currentBuild > 0;

    /// <summary>A verified, newer manifest, or <c>null</c>.</summary>
    public async Task<UpdateManifest?> CheckAsync(CancellationToken cancellationToken)
    {
        if (!Enabled)
        {
            return null;
        }

        using var response = await http.GetAsync(new Uri(serverUri, $"api/agent-updates/{platform}"), cancellationToken).ConfigureAwait(false);
        if (!response.IsSuccessStatusCode)
        {
            return null; // 404: the server has no signed build for this platform
        }

        var offer = await response.Content.ReadFromJsonAsync<UpdateOffer>(cancellationToken).ConfigureAwait(false);
        if (offer is null)
        {
            return null;
        }

        byte[] manifestBytes;
        byte[] signature;
        try
        {
            manifestBytes = Convert.FromBase64String(offer.Manifest);
            signature = Convert.FromBase64String(offer.Signature);
        }
        catch (FormatException)
        {
            return null;
        }

        var manifest = UpdateManifest.Verify(manifestBytes, signature, trustedKey);
        return manifest is not null && manifest.Platform == platform && manifest.Build > currentBuild ? manifest : null;
    }

    /// <summary>
    /// Downloads the file to <paramref name="targetPath"/> (via a temporary file next to it). Returns <c>false</c> – and
    /// leaves nothing behind – if the size or the SHA-256 does not match the signed manifest.
    /// </summary>
    /// <exception cref="TimeoutException">
    /// Nothing arrived for <see cref="StallTimeout"/>, or the download took longer than <see cref="DownloadTimeout"/>.
    /// </exception>
    public async Task<bool> DownloadAsync(UpdateManifest manifest, string targetPath, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(manifest);

        var temp = targetPath + ".download";
        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        deadline.CancelAfter(DownloadTimeout);
        using var stall = CancellationTokenSource.CreateLinkedTokenSource(deadline.Token); // armed once the headers are in
        try
        {
            return await DownloadCoreAsync(manifest, targetPath, temp, stall, deadline.Token).ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (stall.IsCancellationRequested && !cancellationToken.IsCancellationRequested)
        {
            throw new TimeoutException(deadline.IsCancellationRequested
                ? $"The update download did not finish within {DownloadTimeout}."
                : $"The update download received nothing for {StallTimeout}.");
        }
        finally
        {
            if (File.Exists(temp))
            {
                File.Delete(temp);
            }
        }
    }

    private async Task<bool> DownloadCoreAsync(
        UpdateManifest manifest, string targetPath, string temp, CancellationTokenSource stall, CancellationToken deadline)
    {
        // Waiting for the headers is bounded by HttpClient.Timeout and the overall deadline; the stall window starts with
        // the body, so slow headers do not eat into it.
        using var response = await http.GetAsync(
            new Uri(serverUri, $"api/agent-updates/{platform}/file"), HttpCompletionOption.ResponseHeadersRead, deadline).ConfigureAwait(false);
        stall.CancelAfter(StallTimeout);
        var cancellationToken = stall.Token;
        if (!response.IsSuccessStatusCode || (response.Content.Headers.ContentLength is { } length && length != manifest.Size))
        {
            return false;
        }

        using var hash = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
        long total = 0;
        await using (var source = await response.Content.ReadAsStreamAsync(cancellationToken).ConfigureAwait(false))
        await using (var target = new FileStream(temp, FileMode.Create, FileAccess.Write, FileShare.None))
        {
            var buffer = new byte[81920];
            int read;
            while ((read = await source.ReadAsync(buffer, cancellationToken).ConfigureAwait(false)) > 0)
            {
                stall.CancelAfter(StallTimeout); // something arrived: the stall timer starts again
                total += read;
                if (total > manifest.Size)
                {
                    return false;
                }

                hash.AppendData(buffer, 0, read);
                await target.WriteAsync(buffer.AsMemory(0, read), cancellationToken).ConfigureAwait(false);
            }
        }

        if (total != manifest.Size || Convert.ToHexStringLower(hash.GetHashAndReset()) != manifest.Sha256)
        {
            return false;
        }

        File.Move(temp, targetPath, overwrite: true);
        return true;
    }
}
