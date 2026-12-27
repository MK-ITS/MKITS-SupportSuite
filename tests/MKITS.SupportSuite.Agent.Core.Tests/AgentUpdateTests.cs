// SPDX-License-Identifier: AGPL-3.0-only
// Copyright (C) MK-ITSolutions and contributors

using System.Net;
using System.Net.Http.Json;
using System.Security.Cryptography;
using System.Text;
using MKITS.SupportSuite.Agent.Core.Updates;

namespace MKITS.SupportSuite.Agent.Core.Tests;

public sealed class AgentUpdateTests : IDisposable
{
    private static readonly Uri Server = new("https://support.example.com/");

    private readonly ECDsa _releaseKey = ECDsa.Create(ECCurve.NamedCurves.nistP256);
    private readonly string _directory = Path.Combine(Path.GetTempPath(), "mkits-update-" + Guid.NewGuid().ToString("N"));
    private readonly byte[] _file = RandomNumberGenerator.GetBytes(10_000);

    public AgentUpdateTests() => Directory.CreateDirectory(_directory);

    private byte[] PublicKey => _releaseKey.ExportSubjectPublicKeyInfo();

    public void Dispose()
    {
        _releaseKey.Dispose();
        Directory.Delete(_directory, recursive: true);
    }

    [Fact]
    public void Manifest_SignedAndVerified_RoundTrip()
    {
        var bytes = Manifest(build: 200).ToBytes();
        var signature = UpdateManifest.Sign(bytes, _releaseKey);

        var verified = UpdateManifest.Verify(bytes, signature, PublicKey);

        Assert.NotNull(verified);
        Assert.Equal(200, verified.Build);
        Assert.Equal("windows-x64", verified.Platform);
    }

    [Fact]
    public void Manifest_TamperedWrongKeyOrMissingKey_IsRejected()
    {
        var bytes = Manifest(build: 200).ToBytes();
        var signature = UpdateManifest.Sign(bytes, _releaseKey);
        using var otherKey = ECDsa.Create(ECCurve.NamedCurves.nistP256);
        var tampered = Encoding.UTF8.GetBytes(Encoding.UTF8.GetString(bytes).Replace("\"build\":200", "\"build\":999", StringComparison.Ordinal));

        Assert.Null(UpdateManifest.Verify(tampered, signature, PublicKey));
        Assert.Null(UpdateManifest.Verify(bytes, signature, otherKey.ExportSubjectPublicKeyInfo()));
        Assert.Null(UpdateManifest.Verify(bytes, signature, null));
    }

    [Fact]
    public void Manifest_SignedButImplausible_IsRejected()
    {
        var invalid = new UpdateManifest("Other", "windows-x64", 200, null, new string('a', 64), 10);
        var bytes = invalid.ToBytes();

        Assert.Null(UpdateManifest.Verify(bytes, UpdateManifest.Sign(bytes, _releaseKey), PublicKey));
    }

    [Theory]
    [InlineData(200, "windows-x64", true)]
    [InlineData(100, "windows-x64", false)] // same build
    [InlineData(50, "windows-x64", false)]  // downgrade
    [InlineData(200, "linux-x64", false)]   // other platform
    public async Task Check_OffersOnlyNewerBuildsForThisPlatform(long build, string platform, bool offered)
    {
        using var http = new HttpClient(new FakeServer(Offer(Manifest(build, platform)), _file));
        var client = new AgentUpdateClient(http, Server, "windows-x64", currentBuild: 100, PublicKey);

        var manifest = await client.CheckAsync(CancellationToken.None);

        Assert.Equal(offered, manifest is not null);
    }

    [Fact]
    public async Task Check_Disabled_WithoutKeyOrForLocalBuilds()
    {
        using var http = new HttpClient(new FakeServer(Offer(Manifest(200)), _file));

        Assert.False(new AgentUpdateClient(http, Server, "windows-x64", 100, null).Enabled);
        Assert.False(new AgentUpdateClient(http, Server, "windows-x64", 0, PublicKey).Enabled);
        Assert.Null(await new AgentUpdateClient(http, Server, "windows-x64", 0, PublicKey).CheckAsync(CancellationToken.None));
    }

    [Fact]
    public async Task Download_VerifiesSizeAndHash()
    {
        var manifest = Manifest(200);
        var target = Path.Combine(_directory, "MKITS-Agent.exe");

        using (var good = new HttpClient(new FakeServer(Offer(manifest), _file)))
        {
            Assert.True(await new AgentUpdateClient(good, Server, "windows-x64", 100, PublicKey).DownloadAsync(manifest, target, CancellationToken.None));
            Assert.Equal(_file, await File.ReadAllBytesAsync(target));
        }

        File.Delete(target);
        var forged = (byte[])_file.Clone();
        forged[0] ^= 0xFF;
        using (var evil = new HttpClient(new FakeServer(Offer(manifest), forged)))
        {
            Assert.False(await new AgentUpdateClient(evil, Server, "windows-x64", 100, PublicKey).DownloadAsync(manifest, target, CancellationToken.None));
        }

        Assert.Empty(Directory.EnumerateFiles(_directory)); // nothing left behind
    }

    [Fact]
    public async Task Download_ThatStopsMidway_TimesOut_AndLeavesNothingBehind()
    {
        // The headers arrive, then the server (or a proxy) stops sending: HttpClient.Timeout no longer applies.
        var manifest = Manifest(200);
        using var stalled = new HttpClient(new StallingServer(_file.Length / 2));
        var client = new AgentUpdateClient(stalled, Server, "windows-x64", 100, PublicKey) { StallTimeout = TimeSpan.FromMilliseconds(300) };

        await Assert.ThrowsAsync<TimeoutException>(() => client.DownloadAsync(manifest, Path.Combine(_directory, "MKITS-Agent.exe"), CancellationToken.None));

        Assert.Empty(Directory.EnumerateFiles(_directory));
    }

    [Fact]
    public async Task Download_ThatIsSlowButKeepsReceiving_Succeeds()
    {
        // A whole fleet downloads after a server update: each download is slow, but it keeps receiving.
        var manifest = Manifest(200);
        using var slow = new HttpClient(new SlowServer(_file, chunk: _file.Length / 10, pause: TimeSpan.FromMilliseconds(100)));
        var client = new AgentUpdateClient(slow, Server, "windows-x64", 100, PublicKey) { StallTimeout = TimeSpan.FromMilliseconds(500) };
        var target = Path.Combine(_directory, "MKITS-Agent.exe");

        Assert.True(await client.DownloadAsync(manifest, target, CancellationToken.None)); // about 1 s in all, longer than the stall timeout

        Assert.Equal(_file, await File.ReadAllBytesAsync(target));
    }

    [Fact]
    public async Task Download_WithSlowHeaders_StillGetsTheFullStallWindowForTheBody()
    {
        // Headers after 400 ms, the first piece of the body 300 ms later: both within the 500 ms stall window,
        // which starts only with the body.
        var manifest = Manifest(200);
        using var slow = new HttpClient(new SlowServer(_file, chunk: _file.Length, pause: TimeSpan.FromMilliseconds(300), headerDelay: TimeSpan.FromMilliseconds(400)));
        var client = new AgentUpdateClient(slow, Server, "windows-x64", 100, PublicKey) { StallTimeout = TimeSpan.FromMilliseconds(500) };
        var target = Path.Combine(_directory, "MKITS-Agent.exe");

        Assert.True(await client.DownloadAsync(manifest, target, CancellationToken.None));
        Assert.Equal(_file, await File.ReadAllBytesAsync(target));
    }

    [Fact]
    public async Task Download_ThatTrickles_EndsAtTheOverallLimit()
    {
        var manifest = Manifest(200);
        using var slow = new HttpClient(new SlowServer(_file, chunk: 1, pause: TimeSpan.FromMilliseconds(20)));
        var client = new AgentUpdateClient(slow, Server, "windows-x64", 100, PublicKey)
        {
            StallTimeout = TimeSpan.FromSeconds(5),
            DownloadTimeout = TimeSpan.FromMilliseconds(500),
        };

        var error = await Assert.ThrowsAsync<TimeoutException>(() => client.DownloadAsync(manifest, Path.Combine(_directory, "MKITS-Agent.exe"), CancellationToken.None));

        Assert.Contains("did not finish", error.Message, StringComparison.Ordinal);
        Assert.Empty(Directory.EnumerateFiles(_directory));
    }

    [Fact]
    public async Task Download_CancelledByTheService_IsNotATimeout()
    {
        var manifest = Manifest(200);
        using var stalled = new HttpClient(new StallingServer(10));
        var client = new AgentUpdateClient(stalled, Server, "windows-x64", 100, PublicKey);
        using var stopping = new CancellationTokenSource(TimeSpan.FromMilliseconds(200));

        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => client.DownloadAsync(manifest, Path.Combine(_directory, "MKITS-Agent.exe"), stopping.Token));
        Assert.Empty(Directory.EnumerateFiles(_directory));
    }

    private UpdateManifest Manifest(long build, string platform = "windows-x64") =>
        new(UpdateManifest.ProductName, platform, build, "test", Convert.ToHexStringLower(SHA256.HashData(_file)), _file.Length);

    private UpdateOffer Offer(UpdateManifest manifest)
    {
        var bytes = manifest.ToBytes();
        return new UpdateOffer(Convert.ToBase64String(bytes), Convert.ToBase64String(UpdateManifest.Sign(bytes, _releaseKey)));
    }

    /// <summary>Answers the file request with headers and <paramref name="bytesBeforeStall"/> bytes, then sends nothing more.</summary>
    private sealed class StallingServer(int bytesBeforeStall) : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken) =>
            Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK) { Content = new StreamContent(new StallingStream(bytesBeforeStall)) });
    }

    private sealed class StallingStream(int bytesBeforeStall) : Stream
    {
        private int _left = bytesBeforeStall;

        public override bool CanRead => true;

        public override bool CanSeek => false;

        public override bool CanWrite => false;

        public override long Length => throw new NotSupportedException();

        public override long Position { get => throw new NotSupportedException(); set => throw new NotSupportedException(); }

        public override async ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken cancellationToken = default)
        {
            if (_left > 0)
            {
                var count = Math.Min(_left, buffer.Length);
                buffer.Span[..count].Clear();
                _left -= count;
                return count;
            }

            await Task.Delay(Timeout.Infinite, cancellationToken).ConfigureAwait(false);
            return 0;
        }

        public override Task<int> ReadAsync(byte[] buffer, int offset, int count, CancellationToken cancellationToken) =>
            ReadAsync(buffer.AsMemory(offset, count), cancellationToken).AsTask();

        public override int Read(byte[] buffer, int offset, int count) => throw new NotSupportedException();

        public override void Flush()
        {
        }

        public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();

        public override void SetLength(long value) => throw new NotSupportedException();

        public override void Write(byte[] buffer, int offset, int count) => throw new NotSupportedException();
    }

    /// <summary>Answers after <c>headerDelay</c> and sends the file in pieces of <c>chunk</c> bytes with a pause before each.</summary>
    private sealed class SlowServer(byte[] file, int chunk, TimeSpan pause, TimeSpan headerDelay = default) : HttpMessageHandler
    {
        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            await Task.Delay(headerDelay, cancellationToken);
            return new HttpResponseMessage(HttpStatusCode.OK) { Content = new StreamContent(new SlowStream(file, chunk, pause)) };
        }
    }

    private sealed class SlowStream(byte[] file, int chunk, TimeSpan pause) : Stream
    {
        private int _position;

        public override bool CanRead => true;

        public override bool CanSeek => false;

        public override bool CanWrite => false;

        public override long Length => throw new NotSupportedException();

        public override long Position { get => throw new NotSupportedException(); set => throw new NotSupportedException(); }

        public override async ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken cancellationToken = default)
        {
            if (_position >= file.Length)
            {
                return 0;
            }

            await Task.Delay(pause, cancellationToken).ConfigureAwait(false);
            var count = Math.Min(Math.Min(chunk, buffer.Length), file.Length - _position);
            file.AsSpan(_position, count).CopyTo(buffer.Span);
            _position += count;
            return count;
        }

        public override Task<int> ReadAsync(byte[] buffer, int offset, int count, CancellationToken cancellationToken) =>
            ReadAsync(buffer.AsMemory(offset, count), cancellationToken).AsTask();

        public override int Read(byte[] buffer, int offset, int count) => throw new NotSupportedException();

        public override void Flush()
        {
        }

        public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();

        public override void SetLength(long value) => throw new NotSupportedException();

        public override void Write(byte[] buffer, int offset, int count) => throw new NotSupportedException();
    }

    private sealed class FakeServer(UpdateOffer offer, byte[] file) : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            var path = request.RequestUri!.AbsolutePath;
            HttpResponseMessage response = path switch
            {
                "/api/agent-updates/windows-x64" => new HttpResponseMessage(HttpStatusCode.OK) { Content = JsonContent.Create(offer) },
                "/api/agent-updates/windows-x64/file" => new HttpResponseMessage(HttpStatusCode.OK) { Content = new ByteArrayContent(file) },
                _ => new HttpResponseMessage(HttpStatusCode.NotFound),
            };
            return Task.FromResult(response);
        }
    }
}
