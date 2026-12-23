// SPDX-License-Identifier: AGPL-3.0-only
// Copyright (C) MK-ITSolutions and contributors

using MKITS.SupportSuite.Agent.Core.Devices;

namespace MKITS.SupportSuite.Agent.Core.Tests;

public sealed class ServerAddressTests
{
    private static readonly string[] Pinned = ["support.example.com"];
    private static readonly string[] FromProjectFile = ["a.example.com", "b.example.com"];

    [Theory]
    [InlineData("https://support.example.com/", true)]
    [InlineData("https://SUPPORT.example.com:8443/", true)]
    [InlineData("https://evil.example.net/", false)] // a renamed client or --server pointing elsewhere
    [InlineData("http://support.example.com/", false)] // never plain http to a remote host
    [InlineData("http://localhost:5080/", false)] // not listed: a pinned build is not for development
    public void IsPermitted_PinnedBuild_AcceptsOnlyItsHostsViaHttps(string server, bool expected) =>
        Assert.Equal(expected, ServerAddress.IsPermitted(new Uri(server), Pinned));

    [Theory]
    [InlineData("https://anything.example.org/", true)]
    [InlineData("http://localhost:5080/", true)]
    [InlineData("http://127.0.0.1:5080/", true)]
    [InlineData("http://support.example.com/", false)]
    public void IsPermitted_GenericBuild_AcceptsAnyHttpsServer(string server, bool expected) =>
        Assert.Equal(expected, ServerAddress.IsPermitted(new Uri(server), []));

    [Fact]
    public void Parse_PinnedBuild_RefusesOtherHosts()
    {
        Assert.Equal("https://support.example.com/", ServerAddress.Parse("https://support.example.com/path", Pinned)?.ToString());
        Assert.Null(ServerAddress.Parse("https://evil.example.net", Pinned));
    }

    [Fact]
    public void ReadAllowedHosts_TakesTheListFromAssemblyMetadata()
    {
        // This test assembly carries the metadata (see the project file) like a pinned agent build.
        Assert.Equal(FromProjectFile, ServerAddress.ReadAllowedHosts(typeof(ServerAddressTests).Assembly));
        Assert.Empty(ServerAddress.ReadAllowedHosts(typeof(ServerAddress).Assembly)); // a generic build
        Assert.Empty(ServerAddress.ReadAllowedHosts(null));
    }
}
