// SPDX-License-Identifier: AGPL-3.0-only
// Copyright (C) MK-ITSolutions and contributors

using System.Collections.Concurrent;
using System.Diagnostics;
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

    public void Dispose() => _factory.Dispose();

    [Fact]
    public async Task ThousandDevices_ComeBackTogether_AndTheServerStaysResponsive()
    {
        _ = _factory.Server;
        var devices = await AddDevicesAsync(DeviceCount + 1);
        var peers = new ConcurrentBag<TestPeer>();
        var failures = new ConcurrentBag<string>();
        try
        {
            await using var witness = await ConnectAsync(devices[^1], index: 65_000);
            var report = new List<string>();

            async Task MeasureAsync(string name, Func<Task> work)
            {
                using var stop = new CancellationTokenSource();
                var watching = WatchAsync(witness, stop.Token);
                var clock = Stopwatch.StartNew();
                await work();
                var elapsed = clock.Elapsed;
                await stop.CancelAsync();
                var (slowest, count) = await watching;
                report.Add($"{name} {elapsed.TotalSeconds:F1} s, slowest answer {slowest.TotalMilliseconds:F0} ms of {count}");
            }

            await MeasureAsync("connect", () => Task.WhenAll(devices.Take(DeviceCount).Select((device, index) => Task.Run(async () =>
            {
                try
                {
                    peers.Add(await ConnectAsync(device, index));
                }
                catch (Exception ex)
                {
                    failures.Add($"{ex.GetType().Name}: {ex.Message}");
                }
            }))));
            var hub = _factory.Services.GetRequiredService<SessionHub>();
            await MeasureAsync("drop", async () =>
            {
                foreach (var peer in peers)
                {
                    peer.Abort();
                }

                for (var i = 0; i < 600 && devices.Take(DeviceCount).Any(d => hub.IsDeviceOnline(d.Id)); i++)
                {
                    await Task.Delay(50);
                }
            });
            var service = _factory.Services.GetRequiredService<DeviceService>();
            Guid groupId;
            await using (var db = await _factory.Services.GetRequiredService<IDbContextFactory<MkitsDbContext>>().CreateDbContextAsync())
            {
                groupId = (await db.DeviceGroups.SingleAsync()).Id;
            }

            var token = (await service.CreateTokenAsync(_userId, groupId, null, TimeSpan.FromDays(1), 1000))!;
            await MeasureAsync("enroll", () => Task.WhenAll(Enumerable.Range(0, 300).Select(i => Task.Run(async () =>
            {
                using var key = ECDsa.Create(ECCurve.NamedCurves.nistP256);
                try
                {
                    await service.EnrollAsync(token.Token, key.ExportSubjectPublicKeyInfo(), new DeviceInfo($"NEW-{i}", "windows", null, null, null), IPAddress.Parse("198.51.100.1"));
                }
                catch (Exception ex)
                {
                    failures.Add($"{ex.GetType().Name}: {ex.Message}");
                }
            }))));

            Assert.Fail($"{peers.Count} connected; {string.Join("; ", report)}; {failures.Count} failed ({failures.FirstOrDefault()})");
        }
        finally
        {
            foreach (var peer in peers)
            {
                peer.Abort();
            }
        }
    }

    /// <summary>A connection that is already there asks for a sign of life all the time; returns the longest wait.</summary>
    private static async Task<(TimeSpan Slowest, int Count)> WatchAsync(TestPeer peer, CancellationToken cancellationToken)
    {
        var slowest = TimeSpan.Zero;
        var count = 0;
        while (!cancellationToken.IsCancellationRequested)
        {
            var clock = Stopwatch.StartNew();
            try
            {
                await peer.SendAsync(new Frame { Ping = new Ping { TimestampMs = 1 } });
                if (await peer.ReceiveAsync() is null)
                {
                    break;
                }
            }
            catch (Exception ex) when (ex is System.Net.WebSockets.WebSocketException or IOException or OperationCanceledException)
            {
                slowest = clock.Elapsed > slowest && ex is OperationCanceledException ? clock.Elapsed : slowest;
                break;
            }

            count++;
            slowest = clock.Elapsed > slowest ? clock.Elapsed : slowest;
            await Task.Delay(20, CancellationToken.None);
        }

        return (slowest, count);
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
