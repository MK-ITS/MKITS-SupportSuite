// SPDX-License-Identifier: AGPL-3.0-only
// Copyright (C) MK-ITSolutions and contributors

using MKITS.SupportSuite.Agent.Windows.Elevation;

namespace MKITS.SupportSuite.Agent.Windows.Tests;

public sealed class ElevationTests
{
    [Theory]
    [InlineData("0123456789abcdef0123456789ABCDEF", true)]
    [InlineData("0123456789abcdef0123456789abcde", false)]
    [InlineData("..\\..\\Windows\\System32\\aaaaaaa", false)]
    [InlineData("0123456789abcdef0123456789abcdeg", false)]
    [InlineData(null, false)]
    public void IsValidId_OnlyAcceptsGuidHex(string? id, bool valid)
    {
        Assert.Equal(valid, ElevatedSessionConfig.IsValidId(id));
    }

    [Fact]
    public void ClientIsRunning_NeedsTheSameProcessIdAndStartTime()
    {
        // After a reboot a leftover service must not take an unrelated process with the client's old id for the client.
        using var self = System.Diagnostics.Process.GetCurrentProcess();
        var started = ElevatedSessionConfig.StartTimeOf(self.Id);
        Assert.NotNull(started);

        Assert.True(Config(self.Id, started.Value).ClientIsRunning());
        Assert.False(Config(self.Id, started.Value - TimeSpan.TicksPerSecond).ClientIsRunning()); // same id, other process
        Assert.False(Config(int.MaxValue, started.Value).ClientIsRunning()); // no such process
        Assert.Null(ElevatedSessionConfig.StartTimeOf(int.MaxValue));
    }

    [Fact]
    public void ClientSession_IsTheSessionTheClientRunsIn()
    {
        // The helper starts there – not at the console, where somebody else may be logged on.
        using var self = System.Diagnostics.Process.GetCurrentProcess();
        var started = ElevatedSessionConfig.StartTimeOf(self.Id)!.Value;

        Assert.Equal((uint)self.SessionId, Config(self.Id, started).ClientSession());
        Assert.Null(Config(self.Id, started - TimeSpan.TicksPerSecond).ClientSession());
        Assert.Null(Config(int.MaxValue, started).ClientSession());
    }

    [Fact]
    public void Load_ConfigurationOfAnOlderVersion_NeverMatchesAClient()
    {
        var id = Guid.NewGuid().ToString("N");
        var directory = Directory.CreateTempSubdirectory("mkits-elevation-").FullName;
        try
        {
            using var self = System.Diagnostics.Process.GetCurrentProcess();
            File.WriteAllText(
                Path.Combine(directory, "session.json"),
                $$"""{"Id":"{{id}}","PipeName":"p","ClientProcessId":{{self.Id}},"UserSid":"S-1-5-18"}""");

            var config = ElevatedSessionConfig.Load(id, directory);

            Assert.Equal(self.Id, config.ClientProcessId);
            Assert.False(config.ClientIsRunning());
        }
        finally
        {
            Directory.Delete(directory, recursive: true);
        }
    }

    private static ElevatedSessionConfig Config(int processId, long startedAt) =>
        new(new string('a', 32), "pipe", processId, "S-1-5-18", startedAt);

    [Fact]
    public async Task Protocol_RoundTrip_AndRejectsOversizedMessages()
    {
        using var stream = new MemoryStream();
        var message = HelperProtocol.Build(HelperRequest.Key, w =>
        {
            w.Write("KeyA");
            w.Write(true);
        });

        await HelperProtocol.WriteAsync(stream, message, CancellationToken.None);
        stream.Position = 0;
        Assert.Equal(message, await HelperProtocol.ReadAsync(stream, CancellationToken.None));
        Assert.Null(await HelperProtocol.ReadAsync(stream, CancellationToken.None)); // end of stream

        using var hostile = new MemoryStream(BitConverter.GetBytes(HelperProtocol.MaxMessageSize + 1));
        await Assert.ThrowsAsync<InvalidDataException>(() => HelperProtocol.ReadAsync(hostile, CancellationToken.None));
    }

    [Fact]
    public void Installer_RejectsInvalidArguments()
    {
        Assert.NotEqual(0, ElevationInstaller.Run(["--elevate", "not-an-id", "1", "S-1-5-18"]));
        Assert.NotEqual(0, ElevationInstaller.Run(["--elevate", Guid.NewGuid().ToString("N"), "abc", "S-1-5-18"]));
        Assert.NotEqual(0, ElevationInstaller.Run(["--elevate", Guid.NewGuid().ToString("N"), Environment.ProcessId.ToString(System.Globalization.CultureInfo.InvariantCulture), "not-a-sid"]));
    }

    [Fact]
    public void Installer_RejectsProcessOfAnotherAccount()
    {
        // LocalSystem is never the account of the test process.
        Assert.Equal(12, ElevationInstaller.Run(["--elevate", Guid.NewGuid().ToString("N"), Environment.ProcessId.ToString(System.Globalization.CultureInfo.InvariantCulture), "S-1-5-18"]));
    }
}
