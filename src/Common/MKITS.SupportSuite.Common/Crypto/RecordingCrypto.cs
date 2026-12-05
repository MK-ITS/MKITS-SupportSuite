// SPDX-License-Identifier: AGPL-3.0-only
// Copyright (C) MK-ITSolutions and contributors

using System.Buffers.Binary;
using System.Security.Cryptography;
using System.Text;
using Google.Protobuf;
using MKITS.SupportSuite.Common.Protocol.V0;

namespace MKITS.SupportSuite.Common.Crypto;

/// <summary>
/// Encryption of session recordings to the server's recording key (ADR-0031, docs/protocol.md §6, item 7): ECDH P-256
/// between an ephemeral key of the recording and the server key, HKDF-SHA256 with a random salt, AES-256-GCM per
/// entry with nonce = 0 (32 bit) ‖ sequence (64 bit) and associated data = session id ‖ sequence.
/// </summary>
public static class RecordingCrypto
{
    internal const int SaltSize = 32;

    private static readonly byte[] KdfLabel = Encoding.ASCII.GetBytes("mkits/v0/recording");

    /// <summary>Starts a recording on the agent: a sealer and the header the server needs to open it.</summary>
    public static RecordingSealer Seal(string sessionId, RecordingKey serverKey)
    {
        ArgumentException.ThrowIfNullOrEmpty(sessionId);
        ArgumentNullException.ThrowIfNull(serverKey);
        ArgumentException.ThrowIfNullOrEmpty(serverKey.KeyId);

        using var own = ECDiffieHellman.Create(ECCurve.NamedCurves.nistP256);
        var ownPublicKey = own.ExportSubjectPublicKeyInfo();
        var salt = RandomNumberGenerator.GetBytes(SaltSize);
        var serverPublicKey = serverKey.PublicKey.ToByteArray();
        using var server = ECDiffieHellman.Create();
        server.ImportSubjectPublicKeyInfo(serverPublicKey, out _);
        RequireP256(server);

        var key = DeriveKey(own.DeriveRawSecretAgreement(server.PublicKey), salt, sessionId, serverKey.KeyId, ownPublicKey, serverPublicKey);
        var header = new RecordingHeader
        {
            KeyId = serverKey.KeyId,
            AgentPublicKey = ByteString.CopyFrom(ownPublicKey),
            Salt = ByteString.CopyFrom(salt),
        };
        return new RecordingSealer(sessionId, key, header);
    }

    /// <summary>
    /// Opens a recording on the server with the private key named in <paramref name="header"/>. Throws
    /// <see cref="CryptographicException"/> for a malformed header.
    /// </summary>
    public static RecordingOpener Open(string sessionId, RecordingHeader header, ECDiffieHellman serverKey)
    {
        ArgumentException.ThrowIfNullOrEmpty(sessionId);
        ArgumentNullException.ThrowIfNull(header);
        ArgumentNullException.ThrowIfNull(serverKey);
        if (header.Salt.Length != SaltSize)
        {
            throw new CryptographicException("The recording header has no valid salt.");
        }

        var agentPublicKey = header.AgentPublicKey.ToByteArray();
        using var agent = ECDiffieHellman.Create();
        agent.ImportSubjectPublicKeyInfo(agentPublicKey, out _);
        RequireP256(agent);

        var key = DeriveKey(
            serverKey.DeriveRawSecretAgreement(agent.PublicKey), header.Salt.ToByteArray(), sessionId, header.KeyId, agentPublicKey,
            serverKey.ExportSubjectPublicKeyInfo());
        return new RecordingOpener(sessionId, key);
    }

    internal static void WriteNonce(Span<byte> nonce, ulong sequence)
    {
        nonce[..4].Clear();
        BinaryPrimitives.WriteUInt64BigEndian(nonce[4..], sequence);
    }

    internal static byte[] AssociatedData(byte[] sessionId, ulong sequence)
    {
        var data = new byte[sessionId.Length + 8];
        sessionId.CopyTo(data, 0);
        BinaryPrimitives.WriteUInt64BigEndian(data.AsSpan(sessionId.Length), sequence);
        return data;
    }

    private static byte[] DeriveKey(byte[] secret, byte[] salt, string sessionId, string keyId, byte[] agentPublicKey, byte[] serverPublicKey)
    {
        try
        {
            return HKDF.DeriveKey(
                HashAlgorithmName.SHA256, secret, SessionCrypto.KeySize, salt,
                SessionCrypto.Concat(KdfLabel, Encoding.UTF8.GetBytes(sessionId), Encoding.UTF8.GetBytes(keyId), agentPublicKey, serverPublicKey));
        }
        finally
        {
            CryptographicOperations.ZeroMemory(secret);
        }
    }

    private static void RequireP256(ECDiffieHellman key)
    {
        var curve = key.ExportParameters(includePrivateParameters: false).Curve;
        if (!curve.IsNamed || curve.Oid?.Value != ECCurve.NamedCurves.nistP256.Oid?.Value)
        {
            throw new CryptographicException("Recording keys must be ECDH P-256.");
        }
    }
}

/// <summary>Encrypts the entries of one recording on the agent, numbered from 1. Not thread-safe.</summary>
public sealed class RecordingSealer : IDisposable
{
    private readonly byte[] _sessionId;
    private readonly AesGcm _aes;
    private ulong _sequence;

    internal RecordingSealer(string sessionId, byte[] key, RecordingHeader header)
    {
        _sessionId = Encoding.UTF8.GetBytes(sessionId);
        _aes = new AesGcm(key, SessionCrypto.TagSize);
        CryptographicOperations.ZeroMemory(key);
        Header = header;
    }

    /// <summary>Sent with the first chunk (sequence 1).</summary>
    public RecordingHeader Header { get; }

    /// <summary>Encrypts one serialized <c>RecordingEntry</c>.</summary>
    public (ulong Sequence, byte[] Ciphertext) Seal(ReadOnlySpan<byte> entry)
    {
        if (_sequence == ulong.MaxValue)
        {
            throw new CryptographicException("Sequence space exhausted.");
        }

        var sequence = ++_sequence;
        var output = new byte[entry.Length + SessionCrypto.TagSize];
        Span<byte> nonce = stackalloc byte[SessionCrypto.NonceSize];
        RecordingCrypto.WriteNonce(nonce, sequence);
        _aes.Encrypt(nonce, entry, output.AsSpan(0, entry.Length), output.AsSpan(entry.Length), RecordingCrypto.AssociatedData(_sessionId, sequence));
        return (sequence, output);
    }

    public void Dispose() => _aes.Dispose();
}

/// <summary>Decrypts the entries of one recording on the server, in their order. Not thread-safe.</summary>
public sealed class RecordingOpener : IDisposable
{
    private readonly byte[] _sessionId;
    private readonly AesGcm _aes;
    private ulong _last;

    internal RecordingOpener(string sessionId, byte[] key)
    {
        _sessionId = Encoding.UTF8.GetBytes(sessionId);
        _aes = new AesGcm(key, SessionCrypto.TagSize);
        CryptographicOperations.ZeroMemory(key);
    }

    /// <summary>
    /// The serialized entry, or <c>null</c> if authentication fails or <paramref name="sequence"/> does not increase
    /// (forged, replayed or reordered). Never throws for hostile input.
    /// </summary>
    public byte[]? Open(ulong sequence, ReadOnlySpan<byte> ciphertext)
    {
        if (ciphertext.Length < SessionCrypto.TagSize || sequence <= _last)
        {
            return null;
        }

        var length = ciphertext.Length - SessionCrypto.TagSize;
        var plaintext = new byte[length];
        Span<byte> nonce = stackalloc byte[SessionCrypto.NonceSize];
        RecordingCrypto.WriteNonce(nonce, sequence);
        try
        {
            _aes.Decrypt(nonce, ciphertext[..length], ciphertext[length..], plaintext, RecordingCrypto.AssociatedData(_sessionId, sequence));
        }
        catch (AuthenticationTagMismatchException)
        {
            return null;
        }

        _last = sequence;
        return plaintext;
    }

    public void Dispose() => _aes.Dispose();
}
