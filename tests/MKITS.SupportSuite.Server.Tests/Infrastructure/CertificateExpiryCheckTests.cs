// SPDX-License-Identifier: AGPL-3.0-only
// Copyright (C) MK-ITSolutions and contributors

using System.Net;
using System.Net.Security;
using System.Net.Sockets;
using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using MKITS.SupportSuite.Server.Infrastructure.Configuration;
using MKITS.SupportSuite.Server.Infrastructure.Monitoring;
using MKITS.SupportSuite.Server.Tests.TestSupport;

namespace MKITS.SupportSuite.Server.Tests.Infrastructure;

/// <summary>The warning before the public TLS certificate expires – Let's Encrypt no longer sends one itself.</summary>
public sealed class CertificateExpiryCheckTests
{
    private readonly ManualTimeProvider _time = new();
    private readonly RecordingNotificationOutbox _outbox = new();
    private readonly CertificateCheckOptions _options = new();

    [Theory]
    [InlineData(30, false)]
    [InlineData(14, false)]
    [InlineData(13, true)]
    [InlineData(-2, true)] // already expired
    public async Task Check_WarnsOnlyWithinTheWarningPeriod(int daysLeft, bool warned)
    {
        var probe = new FakeProbe(_time.GetUtcNow().AddDays(daysLeft));

        Assert.Equal(warned, await Check(probe).CheckAsync(CancellationToken.None));

        Assert.Equal(warned ? 1 : 0, _outbox.Items.Count);
        Assert.Equal(("support.example.com", 443), probe.Asked.Single());
        if (warned)
        {
            var notification = _outbox.Items.Single();
            Assert.Equal("Mail_CertificateExpiring_Subject", notification.SubjectKey);
            Assert.Equal(Math.Max(0, daysLeft).ToString(System.Globalization.CultureInfo.InvariantCulture), notification.Arguments[2]);
        }
    }

    [Fact]
    public async Task Check_Unreachable_StaysSilent()
    {
        Assert.False(await Check(new FakeProbe(null)).CheckAsync(CancellationToken.None));
        Assert.Empty(_outbox.Items);
    }

    [Theory]
    [InlineData("http://support.example.com", 14)] // no TLS on the server itself
    [InlineData("https://localhost:5443", 14)] // development
    [InlineData("https://support.example.com", 0)] // turned off
    public async Task Check_WithoutAPublicHttpsAddress_OrTurnedOff_DoesNotConnect(string publicUrl, int warnDays)
    {
        _options.WarnDays = warnDays;
        var probe = new FakeProbe(_time.GetUtcNow());

        Assert.False(await Check(probe, publicUrl).CheckAsync(CancellationToken.None));
        Assert.Empty(probe.Asked);
    }

    [Theory]
    [InlineData(-1, false)]
    [InlineData(0, true)]
    [InlineData(60, true)]
    [InlineData(61, false)]
    public void Options_Validation(int warnDays, bool valid) =>
        Assert.Equal(valid, new CertificateCheckOptionsValidator().Validate(null, new CertificateCheckOptions { WarnDays = warnDays }).Succeeded);

    [Fact]
    public async Task Probe_ReadsTheExpiry_EvenOfACertificateItDoesNotTrust()
    {
        var notAfter = DateTimeOffset.UtcNow.AddDays(5);
        using var certificate = SelfSigned(notAfter);
        using var listener = new TcpListener(IPAddress.Loopback, 0);
        listener.Start();
        var serving = ServeOnceAsync(listener, certificate);

        var read = await new TlsCertificateProbe().ReadExpiryAsync("localhost", ((IPEndPoint)listener.LocalEndpoint).Port, CancellationToken.None);
        await serving;

        Assert.NotNull(read);
        Assert.InRange(read.Value, notAfter.AddSeconds(-2), notAfter.AddSeconds(2));
    }

    [Fact]
    public async Task Probe_NobodyListening_ReturnsNull()
    {
        using var listener = new TcpListener(IPAddress.Loopback, 0);
        listener.Start();
        var port = ((IPEndPoint)listener.LocalEndpoint).Port;
        listener.Stop();

        Assert.Null(await new TlsCertificateProbe().ReadExpiryAsync("localhost", port, CancellationToken.None));
    }

    private static X509Certificate2 SelfSigned(DateTimeOffset notAfter)
    {
        using var key = ECDsa.Create(ECCurve.NamedCurves.nistP256);
        var request = new CertificateRequest("CN=localhost", key, HashAlgorithmName.SHA256);
        using var created = request.CreateSelfSigned(DateTimeOffset.UtcNow.AddDays(-1), notAfter);
        // Through PKCS#12 so that Windows' TLS stack can use the private key.
        return X509CertificateLoader.LoadPkcs12(created.Export(X509ContentType.Pfx), password: null);
    }

    private static async Task ServeOnceAsync(TcpListener listener, X509Certificate2 certificate)
    {
        using var client = await listener.AcceptTcpClientAsync();
        await using var ssl = new SslStream(client.GetStream());
        try
        {
            await ssl.AuthenticateAsServerAsync(new SslServerAuthenticationOptions { ServerCertificate = certificate });
        }
        catch (Exception ex) when (ex is IOException or System.Security.Authentication.AuthenticationException or System.ComponentModel.Win32Exception)
        {
            // The probe does not trust the self-signed certificate and ends the handshake.
        }
    }

    private CertificateExpiryCheck Check(IServerCertificateProbe probe, string publicUrl = "https://support.example.com") =>
        new(probe, new StaticOptionsMonitor<CertificateCheckOptions>(_options), Options.Create(new MkitsOptions { PublicBaseUrl = publicUrl }),
            _outbox, _time, NullLogger<CertificateExpiryCheck>.Instance);

    private sealed class FakeProbe(DateTimeOffset? notAfter) : IServerCertificateProbe
    {
        public List<(string Host, int Port)> Asked { get; } = [];

        public Task<DateTimeOffset?> ReadExpiryAsync(string host, int port, CancellationToken cancellationToken)
        {
            Asked.Add((host, port));
            return Task.FromResult(notAfter);
        }
    }
}
