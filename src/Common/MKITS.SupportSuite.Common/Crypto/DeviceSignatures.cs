// SPDX-License-Identifier: AGPL-3.0-only
// Copyright (C) MK-ITSolutions and contributors

using System.Security.Cryptography;

namespace MKITS.SupportSuite.Common.Crypto;

/// <summary>
/// Viewer-side check of <c>KeyExchange.device_signature</c> (docs/protocol.md §6): a permanent device signs its
/// ephemeral public key (SPKI bytes) with its enrolled ECDSA P-256 device key, IEEE P1363 format (r ‖ s, 64 bytes),
/// SHA-256. A valid signature proves the key exchange comes from the enrolled device and not from a man in the middle
/// (not even a compromised relay). The browser viewer implements the same check with WebCrypto.
/// </summary>
public static class DeviceSignatures
{
    /// <summary>Length of an IEEE P1363 ECDSA P-256 signature.</summary>
    public const int SignatureSize = 64;

    /// <summary>
    /// <c>true</c> if <paramref name="signature"/> is the device key's signature over <paramref name="ephemeralPublicKey"/>.
    /// Never throws for hostile input: a malformed key or signature is simply invalid.
    /// </summary>
    public static bool Verify(ReadOnlySpan<byte> deviceKeySpki, ReadOnlySpan<byte> ephemeralPublicKey, ReadOnlySpan<byte> signature)
    {
        if (signature.Length != SignatureSize || ephemeralPublicKey.IsEmpty)
        {
            return false;
        }

        try
        {
            using var key = ECDsa.Create();
            key.ImportSubjectPublicKeyInfo(deviceKeySpki, out var read);
            if (read != deviceKeySpki.Length || !IsP256(key))
            {
                return false;
            }

            return key.VerifyData(ephemeralPublicKey, signature, HashAlgorithmName.SHA256, DSASignatureFormat.IeeeP1363FixedFieldConcatenation);
        }
        catch (CryptographicException)
        {
            return false;
        }
    }

    /// <summary><c>true</c> if <paramref name="deviceKeySpki"/> is a well-formed ECDSA P-256 SubjectPublicKeyInfo.</summary>
    public static bool IsValidDeviceKey(ReadOnlySpan<byte> deviceKeySpki)
    {
        try
        {
            using var key = ECDsa.Create();
            key.ImportSubjectPublicKeyInfo(deviceKeySpki, out var read);
            return read == deviceKeySpki.Length && IsP256(key);
        }
        catch (CryptographicException)
        {
            return false;
        }
    }

    private static bool IsP256(ECDsa key)
    {
        var curve = key.ExportParameters(includePrivateParameters: false).Curve;
        return curve.IsNamed && curve.Oid?.Value == ECCurve.NamedCurves.nistP256.Oid?.Value;
    }
}
