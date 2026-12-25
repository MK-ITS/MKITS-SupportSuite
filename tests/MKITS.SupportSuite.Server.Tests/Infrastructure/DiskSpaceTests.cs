// SPDX-License-Identifier: AGPL-3.0-only
// Copyright (C) MK-ITSolutions and contributors

using System.Net;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using MKITS.SupportSuite.Server.Features.Notifications;
using MKITS.SupportSuite.Server.Infrastructure.Storage;
using MKITS.SupportSuite.Server.Tests.TestSupport;

namespace MKITS.SupportSuite.Server.Tests.Infrastructure;

/// <summary>Free space on the data volume: the check, the warning to the Admins and the health endpoint.</summary>
public sealed class DiskSpaceTests
{
    private static readonly string[] DiskSpaceArguments = ["100", "2048"];

    [Theory]
    [InlineData(null, 2048L, false)] // unknown counts as enough
    [InlineData(4096L, 2048L, false)]
    [InlineData(2048L, 2048L, false)]
    [InlineData(2047L, 2048L, true)]
    [InlineData(0L, 0L, false)] // check off
    public void Status_IsLow_OnlyBelowAKnownMinimum(long? available, long minimum, bool low) =>
        Assert.Equal(low, new DiskSpaceStatus(available, minimum).IsLow);

    [Fact]
    public void AvailableBytes_OfTheTempFolder_IsKnown()
    {
        Assert.True(DataDirectoryDiskSpace.AvailableBytes(Path.GetTempPath()) > 0);
    }

    [Theory]
    [InlineData(-1L, false)]
    [InlineData(0L, true)]
    [InlineData(2048L, true)]
    [InlineData(StorageOptions.MaxMinFreeMegabytes, true)]
    [InlineData(StorageOptions.MaxMinFreeMegabytes + 1, false)]
    public void Options_Validation(long minFreeMegabytes, bool valid)
    {
        var result = new StorageOptionsValidator().Validate(null, new StorageOptions { MinFreeMegabytes = minFreeMegabytes });

        Assert.Equal(valid, result.Succeeded);
    }

    [Fact]
    public void Monitor_WarnsTheAdminsOnceADay_WhileTheVolumeStaysLow()
    {
        var disk = new FakeDiskSpace();
        var outbox = new RecordingNotificationOutbox();
        var time = new ManualTimeProvider();
        var monitor = new DiskSpaceMonitor(disk, outbox, time, NullLogger<DiskSpaceMonitor>.Instance);

        Assert.False(monitor.Check()); // plenty of space

        disk.Low = true;
        Assert.True(monitor.Check());
        time.Advance(DiskSpaceMonitor.Interval);
        Assert.False(monitor.Check()); // already warned today

        time.Advance(DiskSpaceMonitor.ReminderInterval);
        Assert.True(monitor.Check()); // still low a day later: a reminder

        Assert.Equal(2, outbox.Items.Count);
        var notification = outbox.Items.First();
        Assert.Equal("Mail_DiskSpaceLow_Subject", notification.SubjectKey);
        Assert.Equal(DiskSpaceArguments, notification.Arguments);
    }

    [Fact]
    public async Task Health_WhileTheVolumeIsLow_IsDegradedButStillOk()
    {
        var disk = new FakeDiskSpace { Low = true };
        using var factory = new MkitsWebApplicationFactory { ConfigureServices = services => services.AddSingleton<IDiskSpace>(disk) };
        using var client = factory.CreateClient();

        using var low = await client.GetAsync(new Uri("/health", UriKind.Relative));
        Assert.Equal(HttpStatusCode.OK, low.StatusCode);
        Assert.Equal("Degraded", await low.Content.ReadAsStringAsync());

        disk.Low = false;
        using var fine = await client.GetAsync(new Uri("/health", UriKind.Relative));
        Assert.Equal("Healthy", await fine.Content.ReadAsStringAsync());
    }
}
