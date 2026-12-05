// SPDX-License-Identifier: AGPL-3.0-only
// Copyright (C) MK-ITSolutions and contributors

using System.Security.Cryptography;
using Google.Protobuf;
using MKITS.SupportSuite.Common.Protocol.V0;
using MKITS.SupportSuite.Server.Infrastructure.Configuration;

namespace MKITS.SupportSuite.Server.Features.Recordings;

/// <summary>
/// The server's recording key pairs (ADR-0031): ECDH P-256, PKCS#8 PEM files in <c>/data/keys/recording/</c>
/// (owner-only on Linux), named by their key id. The newest is used for new recordings; older ones stay for playback.
/// </summary>
public sealed class RecordingKeyStore(DataDirectory dataDirectory)
{
    private readonly Lock _gate = new();
    private (string KeyId, byte[] PublicKey)? _current;

    private string Folder => Path.Combine(dataDirectory.KeysPath, "recording");

    /// <summary>The key new recordings are encrypted to (created on first use).</summary>
    public RecordingKey Current()
    {
        lock (_gate)
        {
            if (_current is null)
            {
                Directory.CreateDirectory(Folder);
                var newest = new DirectoryInfo(Folder).GetFiles("*.pem").OrderByDescending(f => f.CreationTimeUtc).FirstOrDefault();
                using var key = newest is null ? Create() : Load(newest.FullName);
                var publicKey = key.ExportSubjectPublicKeyInfo();
                _current = (KeyId(publicKey), publicKey);
            }

            return new RecordingKey { KeyId = _current.Value.KeyId, PublicKey = ByteString.CopyFrom(_current.Value.PublicKey) };
        }
    }

    /// <summary>The private key with <paramref name="keyId"/> (for playback), or <c>null</c> if it is not here.</summary>
    public ECDiffieHellman? Find(string keyId)
    {
        if (!IsKeyId(keyId))
        {
            return null; // never build paths from unchecked input
        }

        var path = Path.Combine(Folder, keyId + ".pem");
        return File.Exists(path) ? Load(path) : null;
    }

    /// <summary>First 16 bytes of SHA-256 over the public key, hex.</summary>
    internal static string KeyId(byte[] publicKey) => Convert.ToHexStringLower(SHA256.HashData(publicKey).AsSpan(0, 16));

    internal static bool IsKeyId(string? value) =>
        value is { Length: 32 } && value.All(c => c is (>= '0' and <= '9') or (>= 'a' and <= 'f'));

    private static ECDiffieHellman Load(string path)
    {
        var key = ECDiffieHellman.Create();
        key.ImportFromPem(File.ReadAllText(path));
        return key;
    }

    private ECDiffieHellman Create()
    {
        var key = ECDiffieHellman.Create(ECCurve.NamedCurves.nistP256);
        var path = Path.Combine(Folder, KeyId(key.ExportSubjectPublicKeyInfo()) + ".pem");
        var options = new FileStreamOptions { Mode = FileMode.CreateNew, Access = FileAccess.Write };
        if (!OperatingSystem.IsWindows())
        {
            options.UnixCreateMode = UnixFileMode.UserRead | UnixFileMode.UserWrite;
        }

        using (var writer = new StreamWriter(path, options))
        {
            writer.Write(key.ExportPkcs8PrivateKeyPem());
        }

        return key;
    }
}
