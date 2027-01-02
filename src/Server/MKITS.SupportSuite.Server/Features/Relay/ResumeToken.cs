// SPDX-License-Identifier: AGPL-3.0-only
// Copyright (C) MK-ITSolutions and contributors

using System.Security.Cryptography;
using System.Text;

namespace MKITS.SupportSuite.Server.Features.Relay;

/// <summary>
/// What a peer needs to come back after a lost connection: 256 random bits, replaced with every connection; only hashes
/// are kept. The token before counts until the peer said something on the new connection: if the answer with the new
/// token got lost on a bad line, the peer could otherwise never come back.
/// </summary>
public sealed class ResumeToken
{
    private readonly byte[] _hash;
    private byte[]? _previousHash;

    private string? _value;

    private ResumeToken(string value, byte[]? previousHash)
    {
        _value = value;
        _hash = Hash(value);
        _previousHash = previousHash;
    }

    /// <param name="presented">The token the peer came back with; <c>null</c> for a new peer.</param>
    public static ResumeToken Create(string? presented = null) =>
        new(Convert.ToBase64String(RandomNumberGenerator.GetBytes(32)), presented is null ? null : Hash(presented));

    /// <summary>The token's text, for <c>AuthResult</c>; forgotten afterwards.</summary>
    public string Take()
    {
        var value = _value ?? throw new InvalidOperationException("The token was sent already.");
        _value = null;
        return value;
    }

    /// <summary>The peer has this token: the one before is worthless.</summary>
    public void Confirm() => _previousHash = null;

    public bool Matches(string token)
    {
        var hash = Hash(token);
        return CryptographicOperations.FixedTimeEquals(_hash, hash)
            || (_previousHash is { } previous && CryptographicOperations.FixedTimeEquals(previous, hash));
    }

    private static byte[] Hash(string token) => SHA256.HashData(Encoding.UTF8.GetBytes(token));
}
