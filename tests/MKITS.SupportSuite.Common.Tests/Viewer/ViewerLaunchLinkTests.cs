// SPDX-License-Identifier: AGPL-3.0-only
// Copyright (C) MK-ITSolutions and contributors

using System.Security.Cryptography;
using MKITS.SupportSuite.Common.Viewer;

namespace MKITS.SupportSuite.Common.Tests.Viewer;

public sealed class ViewerLaunchLinkTests
{
    private const string Ticket = "AbC-12_xyz";
    private static readonly Guid SessionId = Guid.Parse("0192f0c4-1c2d-7a3b-8000-000000000001");

    [Fact]
    public void Create_ThenParse_RoundTrips_WithOriginOnly()
    {
        using var device = ECDsa.Create(ECCurve.NamedCurves.nistP256);
        var key = device.ExportSubjectPublicKeyInfo();

        var link = ViewerLaunchLink.Create(new Uri("https://support.example.com/some/path"), SessionId, Ticket, key).ToString();

        Assert.StartsWith("mkits-viewer://open?server=https%3A%2F%2Fsupport.example.com&session=0192f0c4-1c2d-7a3b-8000-000000000001&ticket=AbC-12_xyz&devicekey=", link, StringComparison.Ordinal);
        Assert.True(ViewerLaunchLink.TryParse(link, out var parsed));
        Assert.Equal(new Uri("https://support.example.com/"), parsed.Server);
        Assert.Equal(SessionId, parsed.SessionId);
        Assert.Equal(Ticket, parsed.Ticket);
        Assert.Equal(key, parsed.DeviceKey);
        Assert.Equal("support.example.com", parsed.ServerDisplayName);
        Assert.Equal(new Uri("wss://support.example.com/ws/viewer"), parsed.ViewerEndpoint);
        Assert.Equal(new Uri("https://support.example.com/sessions/0192f0c4-1c2d-7a3b-8000-000000000001/app"), parsed.ReopenUri);
    }

    [Fact]
    public void Parse_WithoutDeviceKey_AndWithPort()
    {
        var link = ViewerLaunchLink.Create(new Uri("https://support.example.com:8443"), SessionId, Ticket).ToString();

        Assert.DoesNotContain("devicekey", link, StringComparison.Ordinal);
        Assert.True(ViewerLaunchLink.TryParse(link, out var parsed));
        Assert.Null(parsed.DeviceKey);
        Assert.Equal("support.example.com:8443", parsed.ServerDisplayName);
        Assert.Equal(new Uri("https://support.example.com:8443/sessions/0192f0c4-1c2d-7a3b-8000-000000000001/app"), parsed.ReopenUri);
        Assert.Equal(new Uri("wss://support.example.com:8443/ws/viewer"), parsed.ViewerEndpoint);
    }

    [Fact]
    public void SupporterName_IsCarried_Cleaned_AndLimited()
    {
        var link = ViewerLaunchLink.Create(new Uri("https://a.example"), SessionId, Ticket, supporterName: "Sam \u00dcbel\n&x=1").ToString();

        Assert.EndsWith("&name=Sam%20%C3%9Cbel%26x%3D1", link, StringComparison.Ordinal);
        Assert.True(ViewerLaunchLink.TryParse(link, out var parsed));
        Assert.Equal("Sam \u00dcbel&x=1", parsed.SupporterName);

        Assert.Equal(100, ViewerLaunchLink.Create(new Uri("https://a.example"), SessionId, Ticket, supporterName: new string('n', 300)).SupporterName.Length);
        var cutEmoji = ViewerLaunchLink.Create(new Uri("https://a.example"), SessionId, Ticket, supporterName: new string('a', 99) + "\U0001F600");
        Assert.Equal(new string('a', 99), cutEmoji.SupporterName); // the surrogate pair is not cut in half
        Assert.Equal(string.Empty, ViewerLaunchLink.Create(new Uri("https://a.example"), SessionId, Ticket).SupporterName);
    }

    [Fact]
    public void EndsIn_IsCarriedInWholeSeconds_AndOptional()
    {
        var link = ViewerLaunchLink.Create(new Uri("https://a.example"), SessionId, Ticket, endsIn: TimeSpan.FromSeconds(5400.7)).ToString();

        Assert.EndsWith("&endsin=5400", link, StringComparison.Ordinal);
        Assert.True(ViewerLaunchLink.TryParse(link, out var parsed));
        Assert.Equal(TimeSpan.FromSeconds(5400), parsed.EndsIn);

        Assert.True(ViewerLaunchLink.TryParse(ViewerLaunchLink.Create(new Uri("https://a.example"), SessionId, Ticket).ToString(), out var older));
        Assert.Null(older.EndsIn); // links of older servers
        Assert.Equal(TimeSpan.FromDays(7), ViewerLaunchLink.Create(new Uri("https://a.example"), SessionId, Ticket, endsIn: TimeSpan.FromDays(30)).EndsIn);
    }

    [Fact]
    public void Label_IsCarried_Cleaned_AndLimited()
    {
        var link = ViewerLaunchLink.Create(new Uri("https://a.example"), SessionId, Ticket, label: " Ms Smith\t& Co ").ToString();

        Assert.EndsWith("&label=Ms%20Smith%26%20Co", link, StringComparison.Ordinal);
        Assert.True(ViewerLaunchLink.TryParse(link, out var parsed));
        Assert.Equal("Ms Smith& Co", parsed.Label);
        Assert.Equal(60, ViewerLaunchLink.Create(new Uri("https://a.example"), SessionId, Ticket, label: new string('x', 80)).Label.Length);
        Assert.False(ViewerLaunchLink.TryParse(ViewerLaunchLink.Create(new Uri("https://a.example"), SessionId, Ticket).ToString() + "&label=a%0Ab", out _));
    }

    [Theory]
    [InlineData("-1")]
    [InlineData("1e3")]
    [InlineData("")]
    [InlineData("604801")]
    [InlineData("99999999")]
    public void TryParse_RejectsAMalformedTimeLeft(string endsIn)
    {
        var link = ViewerLaunchLink.Create(new Uri("https://a.example"), SessionId, Ticket).ToString() + "&endsin=" + endsIn;

        Assert.False(ViewerLaunchLink.TryParse(link, out _));
    }

    [Fact]
    public void Parse_TrailingSlashAndUpperCaseScheme_AreAccepted()
    {
        Assert.True(ViewerLaunchLink.TryParse($"MKITS-VIEWER://open/?server=https%3A%2F%2Fa.example&session={SessionId}&ticket={Ticket}", out _));
    }

    [Theory]
    [InlineData("http://localhost:5080", true, "ws://localhost:5080/ws/viewer")]
    [InlineData("http://127.0.0.1:5080", true, "ws://127.0.0.1:5080/ws/viewer")]
    [InlineData("http://[::1]:5080", true, "ws://[::1]:5080/ws/viewer")]
    [InlineData("http://support.example.com", false, null)]
    [InlineData("ftp://support.example.com", false, null)]
    [InlineData("https://user:secret@support.example.com", false, null)]
    public void Server_HttpsOrLoopbackHttpOnly(string server, bool supported, string? endpoint)
    {
        Assert.Equal(supported, ViewerLaunchLink.IsSupportedServer(new Uri(server)));
        if (supported)
        {
            Assert.Equal(new Uri(endpoint!), ViewerLaunchLink.Create(new Uri(server), SessionId, Ticket).ViewerEndpoint);
        }
        else
        {
            Assert.Throws<ArgumentException>(() => ViewerLaunchLink.Create(new Uri(server), SessionId, Ticket));
        }
    }

    [Theory]
    [InlineData("")]
    [InlineData("https://support.example.com")]
    [InlineData("mkits-viewer://other?server=https%3A%2F%2Fa.example&session={0}&ticket=t")]
    [InlineData("mkits-viewer://open/x?server=https%3A%2F%2Fa.example&session={0}&ticket=t")]
    [InlineData("mkits-viewer://open?server=https%3A%2F%2Fa.example&session={0}&ticket=t#fragment")]
    [InlineData("mkits-viewer://user@open?server=https%3A%2F%2Fa.example&session={0}&ticket=t")]
    [InlineData("mkits-viewer://open:1?server=https%3A%2F%2Fa.example&session={0}&ticket=t")]
    [InlineData("mkits-viewer://open?session={0}&ticket=t")]
    [InlineData("mkits-viewer://open?server=https%3A%2F%2Fa.example&ticket=t")]
    [InlineData("mkits-viewer://open?server=https%3A%2F%2Fa.example&session={0}")]
    [InlineData("mkits-viewer://open?server=http%3A%2F%2Fa.example&session={0}&ticket=t")]
    [InlineData("mkits-viewer://open?server=https%3A%2F%2Fa.example%2Fpath&session={0}&ticket=t")]
    [InlineData("mkits-viewer://open?server=https%3A%2F%2Fa.example%3Fq%3D1&session={0}&ticket=t")]
    [InlineData("mkits-viewer://open?server=https%3A%2F%2Fa.example&server=https%3A%2F%2Fb.example&session={0}&ticket=t")]
    [InlineData("mkits-viewer://open?server=https%3A%2F%2Fa.example&session=not-a-guid&ticket=t")]
    [InlineData("mkits-viewer://open?server=https%3A%2F%2Fa.example&session=00000000-0000-0000-0000-000000000000&ticket=t")]
    [InlineData("mkits-viewer://open?server=https%3A%2F%2Fa.example&session={0}&ticket=")]
    [InlineData("mkits-viewer://open?server=https%3A%2F%2Fa.example&session={0}&ticket=a%20b")]
    [InlineData("mkits-viewer://open?server=https%3A%2F%2Fa.example&session={0}&ticket=t&devicekey=AQL7")]
    [InlineData("mkits-viewer://open?server=https%3A%2F%2Fa.example&session={0}&ticket=t&devicekey=%2B%2F")]
    [InlineData("mkits-viewer://open?server=https%3A%2F%2Fa.example&session={0}&ticket=t&noequals")]
    [InlineData("mkits-viewer://open?server=https%3A%2F%2Fa.example&session={0}&ticket=t&name=a%0Ab")]
    public void TryParse_RejectsAnythingElse(string template)
    {
        var link = string.Format(System.Globalization.CultureInfo.InvariantCulture, template, SessionId);

        Assert.False(ViewerLaunchLink.TryParse(link, out var parsed));
        Assert.Null(parsed);
    }

    [Fact]
    public void TryParse_RejectsOverlongLinksAndTickets()
    {
        Assert.False(ViewerLaunchLink.TryParse($"mkits-viewer://open?server=https%3A%2F%2Fa.example&session={SessionId}&ticket={new string('a', 101)}", out _));
        Assert.False(ViewerLaunchLink.TryParse($"mkits-viewer://open?server=https%3A%2F%2Fa.example&session={SessionId}&ticket=t&x={new string('a', 2100)}", out _));
        Assert.False(ViewerLaunchLink.TryParse(null, out _));
        Assert.False(ViewerLaunchLink.TryParse($"mkits-viewer://open?server=https%3A%2F%2Fa.example&session={SessionId}&ticket=t&name={new string('n', 101)}", out _));
    }

    [Fact]
    public void Create_RejectsInvalidValues()
    {
        var server = new Uri("https://support.example.com");

        Assert.Throws<ArgumentException>(() => ViewerLaunchLink.Create(server, Guid.Empty, Ticket));
        Assert.Throws<ArgumentException>(() => ViewerLaunchLink.Create(server, SessionId, "with space"));
        Assert.Throws<ArgumentException>(() => ViewerLaunchLink.Create(server, SessionId, Ticket, [1, 2, 3]));
        Assert.Null(ViewerLaunchLink.Create(server, SessionId, Ticket, []).DeviceKey);
    }
}
