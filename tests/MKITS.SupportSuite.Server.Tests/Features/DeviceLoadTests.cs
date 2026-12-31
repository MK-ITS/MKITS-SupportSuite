// SPDX-License-Identifier: AGPL-3.0-only
// Copyright (C) MK-ITSolutions and contributors

using System.Net;
using System.Security.Cryptography;
using Google.Protobuf;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using MKITS.SupportSuite.Common.Protocol.V0;
using MKITS.SupportSuite.Server.Features.Devices;
using MKITS.SupportSuite.Server.Features.Identity;
using MKITS.SupportSuite.Server.Features.Relay;
using MKITS.SupportSuite.Server.Infrastructure.Data;
using MKITS.SupportSuite.Server.Tests.TestSupport;

namespace MKITS.SupportSuite.Server.Tests.Features;

/// <summary>
/// The planned size (WORKPLAN Q18): 1000 installed devices. After a restart of the server they all come back within
/// seconds, and a session that is already running must not notice.
/// </summary>
public sealed class DeviceLoadTests : IDisposable
{
    private const int DeviceCount = 1000;

    private readonly MkitsWebApplicationFactory _factory = new();
    private readonly Guid _userId = Guid.NewGuid();
    private readonly List<ECDsa> _keys = [];

    private DeviceService Devices => _factory.Services.GetRequiredService<DeviceService>();

    private SessionHub Hub => _factory.Services.GetRequiredService<SessionHub>();

    public void Dispose()
    {
        _factory.Dispose();
        _keys.ForEach(key => key.Dispose());
    }

    [Fact]
    public async Task ThousandDevices_ConnectTogether_AndTheServerStopsInTime()
    {
        _ = _factory.Server;
        var devices = await AddDevicesAsync(DeviceCount);

        var peers = await Task.WhenAll(devices.Select((device, index) => Task.Run(() => ConnectAsync(device, index))));
        try
        {
            Assert.All(devices, device => Assert.True(Hub.IsDeviceOnline(device.Id)));

            // Agents answer when the server closes. All of that within the time RelayShutdown has.
            var closing = peers.Select(async peer =>
            {
                Assert.Null(await peer.ReceiveAsync());
                await peer.DisposeAsync();
            }).ToList();
            using var timeout = new CancellationTokenSource(RelayShutdown.Timeout);
            await Hub.ShutdownAsync(timeout.Token);
            await Task.WhenAll(closing);
            Assert.All(devices, device => Assert.False(Hub.IsDeviceOnline(device.Id)));

            // Stored a moment later, all together (DeviceSightingWriter).
            await using var db = await _factory.Services.GetRequiredService<IDbContextFactory<MkitsDbContext>>().CreateDbContextAsync();
            var stored = 0;
            for (var i = 0; i < 100 && stored < DeviceCount; i++)
            {
                await Task.Delay(100);
                stored = await db.Devices.CountAsync(d => d.LastSeenAt != null && d.LastIp != null);
            }

            Assert.Equal(DeviceCount, stored);
        }
        finally
        {
            foreach (var peer in peers)
            {
                peer.Abort();
            }
        }
    }

    [Fact]
    public async Task Devices_ComeOnline_WhileAnotherWriterHoldsTheDatabase()
    {
        _ = _factory.Server;
        var devices = await AddDevicesAsync(50);
        await using var db = await _factory.Services.GetRequiredService<IDbContextFactory<MkitsDbContext>>().CreateDbContextAsync();
        await using var writing = await db.Database.BeginTransactionAsync(); // takes the write lock at once

        // Coming online only reads. A write per connection would wait for the lock here, each with a thread of its own.
        var peers = await Task.WhenAll(devices.Select((device, index) => Task.Run(() => ConnectAsync(device, index))));

        Assert.All(devices, device => Assert.True(Hub.IsDeviceOnline(device.Id)));
        foreach (var peer in peers)
        {
            peer.Abort();
        }
    }

    [Fact]
    public async Task RollOut_WaitingForTheDatabase_DoesNotHoldUpOtherConnections()
    {
        _ = _factory.Server;
        var devices = await AddDevicesAsync(1);
        var token = (await Devices.CreateTokenAsync(_userId, await GroupIdAsync(), null, TimeSpan.FromDays(1), 1000))!;
        await using var witness = await ConnectAsync(devices[0], index: 0);
        await using var db = await _factory.Services.GetRequiredService<IDbContextFactory<MkitsDbContext>>().CreateDbContextAsync();
        await using var writing = await db.Database.BeginTransactionAsync();

        var enrollments = Enumerable.Range(0, 200).Select(i => Task.Run(() => EnrollAsync(token.Token, i))).ToList();
        await Task.Delay(200);
        for (var i = 1ul; i <= 5; i++)
        {
            // With a waiting thread per enrollment, none was left to answer this for many seconds (the test gives up after ten).
            await witness.SendAsync(new Frame { Ping = new Ping { TimestampMs = i } });
            Assert.Equal(i, (await witness.ExpectAsync(Frame.BodyOneofCase.Pong)).Pong.TimestampMs);
        }

        Assert.DoesNotContain(enrollments, enrollment => enrollment.IsCompleted);
        await writing.RollbackAsync();
        Assert.All(await Task.WhenAll(enrollments), result => Assert.Null(result.ErrorCode));
    }

    // ------------------------------------------------------------------ helpers

    private async Task<EnrollResult> EnrollAsync(string token, int index)
    {
        using var key = ECDsa.Create(ECCurve.NamedCurves.nistP256);
        return await Devices.EnrollAsync(
            token, key.ExportSubjectPublicKeyInfo(), new DeviceInfo($"NEW-{index}", "windows", null, null, null), IPAddress.Parse("198.51.100.1"));
    }

    private async Task<Guid> GroupIdAsync()
    {
        await using var db = await _factory.Services.GetRequiredService<IDbContextFactory<MkitsDbContext>>().CreateDbContextAsync();
        return await db.DeviceGroups.Select(g => g.Id).SingleAsync();
    }

    private async Task<TestPeer> ConnectAsync((Guid Id, ECDsa Key) device, int index)
    {
        // Each device from an address of its own: the limit per address is another matter.
        var address = new IPAddress([198, 18, (byte)(index >> 8), (byte)index]).ToString();
        var peer = await TestPeer.ConnectAsync(_factory.Server, "/ws/agent", address);
        var hello = await peer.HelloAsync(PeerRole.Agent);
        var signature = device.Key.SignData(hello.Nonce.ToByteArray(), HashAlgorithmName.SHA256, DSASignatureFormat.IeeeP1363FixedFieldConcatenation);
        await peer.SendAsync(new Frame
        {
            Authenticate = new Authenticate { DeviceSignature = new DeviceSignature { DeviceId = device.Id.ToString(), Signature = ByteString.CopyFrom(signature) } },
        });
        await peer.ExpectAsync(Frame.BodyOneofCase.AuthResult);
        return peer;
    }

    private async Task<List<(Guid Id, ECDsa Key)>> AddDevicesAsync(int count)
    {
        await using var db = await _factory.Services.GetRequiredService<IDbContextFactory<MkitsDbContext>>().CreateDbContextAsync();
        var now = DateTimeOffset.UtcNow;
        var group = new DeviceGroup { Id = Guid.NewGuid(), Name = "load", CreatedAt = now };
        db.DeviceGroups.Add(group);
        db.Users.Add(new MkitsUser { Id = _userId, UserName = "admin", Email = "admin@example.test", DisplayName = "Admin" });
        var devices = new List<(Guid, ECDsa)>();
        for (var i = 0; i < count; i++)
        {
            var key = ECDsa.Create(ECCurve.NamedCurves.nistP256);
            _keys.Add(key);
            var device = new Device
            {
                Id = Guid.NewGuid(),
                GroupId = group.Id,
                Name = $"PC-{i:0000}",
                Platform = "windows",
                PublicKey = key.ExportSubjectPublicKeyInfo(),
                Status = DeviceStatus.Active,
                EnrolledAt = now,
            };
            db.Devices.Add(device);
            devices.Add((device.Id, key));
        }

        await db.SaveChangesAsync();
        return devices;
    }
}
