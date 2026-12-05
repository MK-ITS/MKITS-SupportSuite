// SPDX-License-Identifier: AGPL-3.0-only
// Copyright (C) MK-ITSolutions and contributors

using System.Security.Cryptography;
using Google.Protobuf;
using MKITS.SupportSuite.Common.Crypto;
using MKITS.SupportSuite.Common.Protocol.V0;

namespace MKITS.SupportSuite.Common.Tests.Crypto;

public sealed class RecordingCryptoTests : IDisposable
{
    private const string SessionId = "0192f0c4-1c2d-7a3b-8000-000000000002";

    private readonly ECDiffieHellman _server = ECDiffieHellman.Create(ECCurve.NamedCurves.nistP256);

    public void Dispose() => _server.Dispose();

    [Fact]
    public void SealedEntries_OpenWithTheServerKey_InOrder()
    {
        using var sealer = RecordingCrypto.Seal(SessionId, ServerKey());
        var first = sealer.Seal(Entry("hello"));
        var second = sealer.Seal(Entry("world"));

        using var opener = RecordingCrypto.Open(SessionId, sealer.Header, _server);

        Assert.Equal((1UL, 2UL), (first.Sequence, second.Sequence));
        Assert.Equal("hello", RecordingEntry.Parser.ParseFrom(opener.Open(first.Sequence, first.Ciphertext)!).Chat.Text);
        Assert.Equal("world", RecordingEntry.Parser.ParseFrom(opener.Open(second.Sequence, second.Ciphertext)!).Chat.Text);
        Assert.Equal("k1", sealer.Header.KeyId);
        Assert.Equal(32, sealer.Header.Salt.Length);
    }

    [Fact]
    public void Open_RejectsTamperingReplayReorderingAndOtherSessions()
    {
        using var sealer = RecordingCrypto.Seal(SessionId, ServerKey());
        var first = sealer.Seal(Entry("a"));
        var second = sealer.Seal(Entry("b"));
        var tampered = (byte[])second.Ciphertext.Clone();
        tampered[0] ^= 1;

        using var opener = RecordingCrypto.Open(SessionId, sealer.Header, _server);
        using var otherSession = RecordingCrypto.Open("another-session", sealer.Header, _server);

        Assert.Null(opener.Open(second.Sequence, tampered));
        Assert.Null(opener.Open(first.Sequence, second.Ciphertext)); // wrong sequence for this ciphertext
        Assert.NotNull(opener.Open(second.Sequence, second.Ciphertext));
        Assert.Null(opener.Open(first.Sequence, first.Ciphertext)); // behind the last one
        Assert.Null(opener.Open(3, [1, 2, 3])); // shorter than a tag
        Assert.Null(otherSession.Open(first.Sequence, first.Ciphertext));
    }

    [Fact]
    public void Open_WithAnotherServerKey_ReadsNothing()
    {
        using var sealer = RecordingCrypto.Seal(SessionId, ServerKey());
        var entry = sealer.Seal(Entry("secret"));
        using var other = ECDiffieHellman.Create(ECCurve.NamedCurves.nistP256);

        using var opener = RecordingCrypto.Open(SessionId, sealer.Header, other);

        Assert.Null(opener.Open(entry.Sequence, entry.Ciphertext));
    }

    [Fact]
    public void Seal_RefusesKeysThatAreNotP256_AndOpenRefusesBadHeaders()
    {
        using var p384 = ECDiffieHellman.Create(ECCurve.NamedCurves.nistP384);
        var wrongCurve = new RecordingKey { KeyId = "k", PublicKey = ByteString.CopyFrom(p384.ExportSubjectPublicKeyInfo()) };

        Assert.Throws<CryptographicException>(() => RecordingCrypto.Seal(SessionId, wrongCurve));

        // Also 256 bits, but not P-256.
        using var brainpool = ECDiffieHellman.Create(ECCurve.NamedCurves.brainpoolP256r1);
        var otherCurve = new RecordingKey { KeyId = "k", PublicKey = ByteString.CopyFrom(brainpool.ExportSubjectPublicKeyInfo()) };
        Assert.Throws<CryptographicException>(() => RecordingCrypto.Seal(SessionId, otherCurve));

        using var sealer = RecordingCrypto.Seal(SessionId, ServerKey());
        var noSalt = sealer.Header.Clone();
        noSalt.Salt = ByteString.Empty;
        var garbage = sealer.Header.Clone();
        garbage.AgentPublicKey = ByteString.CopyFrom(1, 2, 3);

        Assert.Throws<CryptographicException>(() => RecordingCrypto.Open(SessionId, noSalt, _server));
        Assert.ThrowsAny<CryptographicException>(() => RecordingCrypto.Open(SessionId, garbage, _server));
    }

    private static byte[] Entry(string text) =>
        new RecordingEntry { OffsetMs = 5, Chat = new RecordedChat { Author = "A", Text = text } }.ToByteArray();

    private RecordingKey ServerKey() => new() { KeyId = "k1", PublicKey = ByteString.CopyFrom(_server.ExportSubjectPublicKeyInfo()) };
}
