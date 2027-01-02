// SPDX-License-Identifier: AGPL-3.0-only
// Copyright (C) MK-ITSolutions and contributors

using System.Buffers.Binary;
using System.Diagnostics;
using Google.Protobuf;
using Microsoft.AspNetCore.Identity;
using Microsoft.Extensions.DependencyInjection;
using MKITS.SupportSuite.Common.Protocol.V0;
using MKITS.SupportSuite.Server.Features.Identity;
using MKITS.SupportSuite.Server.Features.Sessions;
using MKITS.SupportSuite.Server.Tests.TestSupport;
using Xunit.Abstractions;
using WireStatus = MKITS.SupportSuite.Common.Protocol.V0.SessionStatus;

namespace MKITS.SupportSuite.Server.Tests.Features;

/// <summary>
/// The relay under the expected load (WORKPLAN Q18: up to 50 concurrent sessions on one server): every session's frames
/// reach its own viewer, completely and in order, while all sessions stream at the same time.
/// </summary>
public sealed class RelayLoadTests(ITestOutputHelper output) : IAsyncLifetime, IDisposable
{
    private const int SessionCount = 50;
    private const int FramesPerSession = 40;
    private const int FrameBytes = 32 * 1024;

    private MkitsWebApplicationFactory _factory = default!;
    private Guid _supporterId;

    private SessionService Sessions => _factory.Services.GetRequiredService<SessionService>();

    public async Task InitializeAsync()
    {
        _factory = new MkitsWebApplicationFactory
        {
            Settings = new Dictionary<string, string>
            {
                ["Mkits:Sessions:MaxActiveCodes"] = "100",
                ["Mkits:Sessions:MaxActiveCodesPerUser"] = "100",
            },
        };
        _ = _factory.Server;

        await using var scope = _factory.Services.CreateAsyncScope();
        var users = scope.ServiceProvider.GetRequiredService<UserManager<MkitsUser>>();
        var supporter = new MkitsUser { Id = Guid.NewGuid(), UserName = "load", Email = "load@example.test", DisplayName = "Load Test" };
        Assert.True((await users.CreateAsync(supporter, "a long test passphrase")).Succeeded);
        Assert.True((await users.AddToRoleAsync(supporter, Roles.User)).Succeeded);
        _supporterId = supporter.Id;
    }

    public Task DisposeAsync() => Task.CompletedTask;

    public void Dispose() => _factory?.Dispose();

    [Fact]
    public async Task FiftyConcurrentSessions_EveryFrameReachesItsOwnViewer_InOrder()
    {
        // Set up one after another: one supporter may hold only a few open viewer tickets (security review F6), and the
        // load that matters is the streaming below, where all sessions run at the same time.
        var setup = Stopwatch.StartNew();
        var pairs = new List<(TestPeer Agent, TestPeer Viewer, Guid SessionId, int Index)>();
        for (var i = 0; i < SessionCount; i++)
        {
            var result = await Sessions.CreateAdHocAsync(_supporterId, $"load {i}");
            pairs.Add(await StartAsync(Assert.IsType<CreatedSession>(result.Session), i));
        }

        output.WriteLine($"{SessionCount} sessions active after {setup.ElapsedMilliseconds} ms");

        try
        {
            var streaming = Stopwatch.StartNew();
            var receiving = pairs.Select(pair => ReceiveAllAsync(pair.Viewer, pair.Index)).ToArray();
            await Task.WhenAll(pairs.Select(pair => SendAllAsync(pair.Agent, pair.SessionId, pair.Index)));
            await Task.WhenAll(receiving).WaitAsync(TimeSpan.FromSeconds(90));

            var megabytes = SessionCount * FramesPerSession * (double)FrameBytes / (1024 * 1024);
            output.WriteLine($"{megabytes:F0} MB relayed in {streaming.ElapsedMilliseconds} ms ({megabytes / streaming.Elapsed.TotalSeconds:F0} MB/s)");
        }
        finally
        {
            foreach (var pair in pairs)
            {
                await pair.Agent.DisposeAsync();
                await pair.Viewer.DisposeAsync();
            }
        }
    }

    private async Task<(TestPeer Agent, TestPeer Viewer, Guid SessionId, int Index)> StartAsync(CreatedSession session, int index)
    {
        var (agent, _, _) = await TestPeer.ConnectAgentAsync(_factory.Server, session.Code);
        var ticket = Assert.IsType<string>(await Sessions.IssueTicketAsync(_factory, session.SessionId, _supporterId, userIsAdmin: false));
        var (viewer, _) = await TestPeer.ConnectViewerAsync(_factory.Server, ticket);

        var request = (await agent.ExpectEventuallyAsync(Frame.BodyOneofCase.ConsentRequest)).ConsentRequest;
        await agent.SendAsync(new Frame { ConsentResponse = new ConsentResponse { SessionId = request.SessionId, ViewerId = request.ViewerId, Granted = true } });
        await viewer.ExpectEventuallyAsync(Frame.BodyOneofCase.SessionState, f => f.SessionState.Status == WireStatus.Active);
        return (agent, viewer, session.SessionId, index);
    }

    /// <summary>The agent streams video frames; each carries its session's index so a mix-up would show.</summary>
    private static async Task SendAllAsync(TestPeer agent, Guid sessionId, int index)
    {
        var payload = new byte[FrameBytes];
        BinaryPrimitives.WriteInt32BigEndian(payload, index);
        var ciphertext = ByteString.CopyFrom(payload); // immutable: built once, not per frame
        var wireSessionId = sessionId.ToString();
        for (var sequence = 1UL; sequence <= FramesPerSession; sequence++)
        {
            await agent.SendAsync(new Frame
            {
                SessionData = new SessionData
                {
                    SessionId = wireSessionId,
                    Channel = (uint)Channel.Video,
                    Sequence = sequence,
                    Ciphertext = ciphertext,
                },
            });
        }
    }

    private static async Task ReceiveAllAsync(TestPeer viewer, int index)
    {
        for (var expected = 1UL; expected <= FramesPerSession; expected++)
        {
            var data = (await viewer.ExpectEventuallyAsync(Frame.BodyOneofCase.SessionData)).SessionData;
            Assert.Equal(expected, data.Sequence); // complete and in order
            Assert.Equal(index, BinaryPrimitives.ReadInt32BigEndian(data.Ciphertext.Span)); // its own session only
            Assert.Equal(FrameBytes, data.Ciphertext.Length);
        }
    }
}
