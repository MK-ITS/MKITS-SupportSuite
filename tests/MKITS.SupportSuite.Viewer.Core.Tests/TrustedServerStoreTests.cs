// SPDX-License-Identifier: AGPL-3.0-only
// Copyright (C) MK-ITSolutions and contributors

using MKITS.SupportSuite.Viewer.Core.Trust;

namespace MKITS.SupportSuite.Viewer.Core.Tests;

public sealed class TrustedServerStoreTests : IDisposable
{
    private readonly string _directory = Path.Combine(Path.GetTempPath(), $"mkits-viewer-tests-{Guid.NewGuid():N}");

    private string FilePath => Path.Combine(_directory, "sub", "trusted-servers.json");

    public void Dispose()
    {
        if (Directory.Exists(_directory))
        {
            Directory.Delete(_directory, recursive: true);
        }
    }

    [Fact]
    public void Trust_IsRemembered_ByOrigin()
    {
        var store = new TrustedServerStore(FilePath);
        Assert.False(store.IsTrusted(new Uri("https://support.example.com/")));

        store.Trust(new Uri("https://Support.Example.com/"));

        var reloaded = new TrustedServerStore(FilePath);
        Assert.True(reloaded.IsTrusted(new Uri("https://support.example.com/")));
        Assert.False(reloaded.IsTrusted(new Uri("https://support.example.com:8443/"))); // another port is another server
        Assert.False(reloaded.IsTrusted(new Uri("http://support.example.com/")));
        Assert.False(reloaded.IsTrusted(new Uri("https://evil.example.com/")));
    }

    [Fact]
    public void Trust_KeepsOneEntryPerServer_AndAtMostTheLimit()
    {
        var store = new TrustedServerStore(FilePath);
        store.Trust(new Uri("https://a.example/"));
        store.Trust(new Uri("https://a.example/"));
        for (var i = 0; i < TrustedServerStore.MaxEntries; i++)
        {
            store.Trust(new Uri($"https://s{i}.example/"));
        }

        Assert.False(store.IsTrusted(new Uri("https://a.example/"))); // the oldest was dropped
        Assert.True(store.IsTrusted(new Uri($"https://s{TrustedServerStore.MaxEntries - 1}.example/")));
    }

    [Theory]
    [InlineData("not json")]
    [InlineData("{\"https://a.example\": true}")]
    [InlineData("null")]
    public void CorruptFile_MeansNothingTrusted(string content)
    {
        Directory.CreateDirectory(Path.GetDirectoryName(FilePath)!);
        File.WriteAllText(FilePath, content);

        var store = new TrustedServerStore(FilePath);
        Assert.False(store.IsTrusted(new Uri("https://a.example/")));

        store.Trust(new Uri("https://a.example/")); // and it can be repaired
        Assert.True(store.IsTrusted(new Uri("https://a.example/")));
    }
}
