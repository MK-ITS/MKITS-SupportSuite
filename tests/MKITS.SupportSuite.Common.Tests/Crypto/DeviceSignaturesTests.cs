// SPDX-License-Identifier: AGPL-3.0-only
// Copyright (C) MK-ITSolutions and contributors

using System.Security.Cryptography;
using MKITS.SupportSuite.Common.Crypto;

namespace MKITS.SupportSuite.Common.Tests.Crypto;

public sealed class DeviceSignaturesTests
{
    [Fact]
    public void Verify_SignatureOfTheEphemeralKey_IsValid()
    {
        using var device = ECDsa.Create(ECCurve.NamedCurves.nistP256);
        using var ephemeral = new E2EKeyPair();

        Assert.True(DeviceSignatures.Verify(device.ExportSubjectPublicKeyInfo(), ephemeral.PublicKey, Sign(device, ephemeral.PublicKey)));
    }

    [Fact]
    public void Verify_OtherKeyOrOtherData_IsInvalid()
    {
        using var device = ECDsa.Create(ECCurve.NamedCurves.nistP256);
        using var other = ECDsa.Create(ECCurve.NamedCurves.nistP256);
        using var ephemeral = new E2EKeyPair();
        using var substituted = new E2EKeyPair();

        Assert.False(DeviceSignatures.Verify(device.ExportSubjectPublicKeyInfo(), ephemeral.PublicKey, Sign(other, ephemeral.PublicKey)));
        Assert.False(DeviceSignatures.Verify(device.ExportSubjectPublicKeyInfo(), substituted.PublicKey, Sign(device, ephemeral.PublicKey)));
    }

    [Fact]
    public void Verify_MalformedInput_IsInvalid_AndNeverThrows()
    {
        using var device = ECDsa.Create(ECCurve.NamedCurves.nistP256);
        using var ephemeral = new E2EKeyPair();
        var key = device.ExportSubjectPublicKeyInfo();
        var signature = Sign(device, ephemeral.PublicKey);

        Assert.False(DeviceSignatures.Verify(key, ephemeral.PublicKey, signature.AsSpan(0, 63)));
        Assert.False(DeviceSignatures.Verify(key, ephemeral.PublicKey, []));
        Assert.False(DeviceSignatures.Verify(key, [], signature));
        Assert.False(DeviceSignatures.Verify([1, 2, 3], ephemeral.PublicKey, signature));
        Assert.False(DeviceSignatures.Verify([.. key, 0], ephemeral.PublicKey, signature)); // trailing bytes
        Assert.False(DeviceSignatures.Verify(key, ephemeral.PublicKey, device.SignData(ephemeral.PublicKey, HashAlgorithmName.SHA256, DSASignatureFormat.Rfc3279DerSequence)));
    }

    [Fact]
    public void IsValidDeviceKey_OnlyP256()
    {
        using var p256 = ECDsa.Create(ECCurve.NamedCurves.nistP256);
        using var p384 = ECDsa.Create(ECCurve.NamedCurves.nistP384);
        using var rsa = RSA.Create(2048);

        Assert.True(DeviceSignatures.IsValidDeviceKey(p256.ExportSubjectPublicKeyInfo()));
        Assert.False(DeviceSignatures.IsValidDeviceKey(p384.ExportSubjectPublicKeyInfo()));
        Assert.False(DeviceSignatures.IsValidDeviceKey(rsa.ExportSubjectPublicKeyInfo()));
        Assert.False(DeviceSignatures.IsValidDeviceKey([]));
    }

    private static byte[] Sign(ECDsa key, byte[] data) =>
        key.SignData(data, HashAlgorithmName.SHA256, DSASignatureFormat.IeeeP1363FixedFieldConcatenation);
}
