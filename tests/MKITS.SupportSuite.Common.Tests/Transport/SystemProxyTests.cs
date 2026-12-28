// SPDX-License-Identifier: AGPL-3.0-only
// Copyright (C) MK-ITSolutions and contributors

using System.Net;
using MKITS.SupportSuite.Common.Transport;

namespace MKITS.SupportSuite.Common.Tests.Transport;

public sealed class SystemProxyTests
{
    [Fact]
    public void UsesTheSystemProxy_WithTheAccountsCredentials()
    {
        // A company proxy that asks for the Windows sign-in answered 407 when no credentials were offered.
        var system = new WebProxy("http://proxy.example.test:3128", BypassOnLocal: false, BypassList: ["intranet\\.example\\.test"]);
        var proxy = new SystemProxy(system);

        Assert.Equal(new Uri("http://proxy.example.test:3128/"), proxy.GetProxy(new Uri("https://support.example.com/ws/agent")));
        Assert.False(proxy.IsBypassed(new Uri("https://support.example.com/")));
        Assert.True(proxy.IsBypassed(new Uri("https://intranet.example.test/")));
        Assert.Same(CredentialCache.DefaultCredentials, proxy.Credentials);
    }

    [Fact]
    public void KeepsCredentialsTheProxyConfigurationAlreadyHas()
    {
        var configured = new NetworkCredential("svc-mkits", "secret");
        var system = new WebProxy("http://proxy.example.test:3128") { Credentials = configured };

        Assert.Same(configured, new SystemProxy(system).Credentials);
    }

    [Fact]
    public void UpdateDownloads_GoThroughTheSameProxy()
    {
        using var handler = SystemProxy.CreateHandler();

        var sockets = Assert.IsType<SocketsHttpHandler>(handler);
        Assert.True(sockets.UseProxy);
        Assert.IsType<SystemProxy>(sockets.Proxy);
    }
}
