// SPDX-License-Identifier: AGPL-3.0-only
// Copyright (C) MK-ITSolutions and contributors

using System.Buffers.Binary;
using Google.Protobuf;
using Microsoft.AspNetCore.Identity;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using MKITS.SupportSuite.Common.Crypto;
using MKITS.SupportSuite.Common.Protocol;
using MKITS.SupportSuite.Common.Protocol.V0;
using MKITS.SupportSuite.Server.Features.Audit;
using MKITS.SupportSuite.Server.Features.Identity;
using MKITS.SupportSuite.Server.Features.Recordings;
using MKITS.SupportSuite.Server.Features.Sessions;
using MKITS.SupportSuite.Server.Infrastructure.Configuration;
using MKITS.SupportSuite.Server.Infrastructure.Data;
using MKITS.SupportSuite.Server.Infrastructure.Storage;
using MKITS.SupportSuite.Server.Tests.TestSupport;

namespace MKITS.SupportSuite.Server.Tests.Features;

/// <summary>Session recording on the server (ADR-0031): policy, keys, storage of the agent's chunks, retention.</summary>
public sealed class RecordingTests : IAsyncLifetime, IDisposable
{
    private readonly ManualTimeProvider _time = new(DateTimeOffset.UtcNow);
    private readonly FakeDiskSpace _disk = new();
    private MkitsWebApplicationFactory _factory = default!;
    private Guid _supporterId;

    public async Task InitializeAsync()
    {
        _factory = new MkitsWebApplicationFactory
        {
            ConfigureServices = services =>
            {
                services.AddSingleton<TimeProvider>(_time);
                services.AddSingleton<IDiskSpace>(_disk);
            },
            Settings = new Dictionary<string, string>
            {
                ["Mkits:Recording:AdHoc"] = "Required",
                ["Mkits:Recording:MaxBytesPerSession"] = (2 * 1024 * 1024).ToString(System.Globalization.CultureInfo.InvariantCulture),
            },
        };
        _ = _factory.Server;

        await using var scope = _factory.Services.CreateAsyncScope();
        var users = scope.ServiceProvider.GetRequiredService<UserManager<MkitsUser>>();
        var supporter = new MkitsUser { Id = Guid.NewGuid(), UserName = "supporter", Email = "supporter@example.test", DisplayName = "Sam Supporter" };
        Assert.True((await users.CreateAsync(supporter, "a long test passphrase")).Succeeded);
        Assert.True((await users.AddToRoleAsync(supporter, Roles.User)).Succeeded);
        _supporterId = supporter.Id;
    }

    public Task DisposeAsync() => Task.CompletedTask;

    public void Dispose() => _factory?.Dispose();

    [Fact]
    public async Task RequiredRecording_AgentWithoutCapability_IsRefused()
    {
        var created = await CreateSessionAsync();
        await using var agent = await TestPeer.ConnectAsync(_factory.Server, "/ws/agent");
        await agent.HelloAsync(PeerRole.Agent);
        await agent.SendAsync(new Frame { Authenticate = new Authenticate { AdHocCode = new AdHocCode { Code = created.Code } } });

        await agent.ExpectErrorAndCloseAsync(ErrorCodes.RecordingUnsupported);

        // The code is used up: the session ends instead of waiting for a client that can never come.
        var sessions = _factory.Services.GetRequiredService<SessionService>();
        for (var i = 0; i < 100 && (await sessions.GetFactsAsync(created.SessionId))!.Status != Server.Features.Sessions.SessionStatus.Ended; i++)
        {
            await Task.Delay(50);
        }

        var ended = Assert.Single(await sessions.ListAsync(_supporterId, includeEnded: true), s => s.Id == created.SessionId);
        Assert.Equal(Server.Features.Sessions.SessionStatus.Ended, ended.Status);
        Assert.Equal(SessionEndReasons.ClientOutdated, ended.EndReason);
    }

    [Fact]
    public async Task RecordedSession_StoresTheAgentsChunks_ThatOnlyTheServerKeyOpens()
    {
        var created = await CreateSessionAsync();
        var (agent, _, assigned) = await TestPeer.ConnectAgentAsync(_factory.Server, created.Code, RecordingSetup.Capability);
        await using var _ = agent;

        Assert.True(assigned.Recording);
        Assert.Equal(_factory.Services.GetRequiredService<RecordingKeyStore>().Current().KeyId, assigned.RecordingKey.KeyId);

        using var sealer = RecordingCrypto.Seal(assigned.SessionId, assigned.RecordingKey);
        await SendAsync(agent, sealer, assigned.SessionId, "first", header: true);
        await SendAsync(agent, sealer, assigned.SessionId, "second", header: false);
        await agent.SendAsync(new Frame { RecordingData = new RecordingData { SessionId = assigned.SessionId, Sequence = 1, Ciphertext = ByteString.CopyFrom(new byte[20]) } }); // no header: dropped
        await agent.SendAsync(new Frame { EndSession = new EndSession { SessionId = assigned.SessionId } });
        await agent.ExpectEventuallyAsync(Frame.BodyOneofCase.SessionState, f => f.SessionState.Status == Common.Protocol.V0.SessionStatus.Ended);

        var recording = await WaitForEndedRecordingAsync(created.SessionId);
        Assert.Equal(new FileInfo(PathOf(recording)).Length, recording.SizeBytes);
        Assert.False(recording.Truncated);
        Assert.Equal(_time.GetUtcNow().AddDays(30), recording.ExpiresAt);
        Assert.Equal(["first", "second"], ReadChats(recording, assigned.SessionId));
        Assert.True(await AuditedAsync(AuditEventTypes.RecordingStarted));
    }

    [Fact]
    public async Task StorageFailure_EndsTheRecording_NotTheSession()
    {
        // The recordings folder cannot be created (a file is in the way) – like a full or read-only disk.
        var folder = Path.Combine(_factory.DataDirectory, "recordings");
        if (Directory.Exists(folder))
        {
            Directory.Delete(folder, recursive: true);
        }

        await File.WriteAllTextAsync(folder, "in the way");
        try
        {
            var created = await CreateSessionAsync();
            var (agent, _, assigned) = await TestPeer.ConnectAgentAsync(_factory.Server, created.Code, RecordingSetup.Capability);
            await using var _ = agent;

            using var sealer = RecordingCrypto.Seal(assigned.SessionId, assigned.RecordingKey);
            await SendAsync(agent, sealer, assigned.SessionId, "first", header: true);
            await SendAsync(agent, sealer, assigned.SessionId, "second", header: false);

            // The agent's connection is still up and the session goes on.
            await agent.SendAsync(new Frame { Ping = new Ping { TimestampMs = 9 } });
            Assert.Equal(9ul, (await agent.ExpectEventuallyAsync(Frame.BodyOneofCase.Pong)).Pong.TimestampMs);
            await using var db = await _factory.Services.GetRequiredService<IDbContextFactory<MkitsDbContext>>().CreateDbContextAsync();
            Assert.NotEqual(MKITS.SupportSuite.Server.Features.Sessions.SessionStatus.Ended, (await db.Sessions.SingleAsync(x => x.Id == created.SessionId)).Status);
        }
        finally
        {
            File.Delete(folder);
        }
    }

    [Theory]
    [InlineData(false, false)]
    [InlineData(true, true)]
    public async Task OptionalAdHocRecording_FollowsTheSupportersChoice(bool choice, bool recorded)
    {
        using var factory = new MkitsWebApplicationFactory { Settings = new Dictionary<string, string> { ["Mkits:Recording:AdHoc"] = "Optional" } };
        _ = factory.Server;
        await using var scope = factory.Services.CreateAsyncScope();
        var users = scope.ServiceProvider.GetRequiredService<UserManager<MkitsUser>>();
        var supporter = new MkitsUser { Id = Guid.NewGuid(), UserName = "opt", Email = "opt@example.test", DisplayName = "Opt" };
        Assert.True((await users.CreateAsync(supporter, "a long test passphrase")).Succeeded);
        var created = Assert.IsType<CreatedSession>((await factory.Services.GetRequiredService<SessionService>().CreateAdHocAsync(supporter.Id, null, choice)).Session);

        var (agent, _, assigned) = await TestPeer.ConnectAgentAsync(factory.Server, created.Code, RecordingSetup.Capability);
        await using var agentHandle = agent;

        Assert.Equal(recorded, assigned.Recording);
    }

    [Fact]
    public async Task Store_RejectsBadFraming_AndTruncatesAtTheLimit()
    {
        var store = _factory.Services.GetRequiredService<RecordingStore>();
        var key = _factory.Services.GetRequiredService<RecordingKeyStore>().Current();
        var sessionId = Guid.NewGuid();
        using var sealer = RecordingCrypto.Seal(sessionId.ToString(), key);

        var withoutHeader = Chunk(sealer, sessionId, 1_000, header: false);
        Assert.Equal(RecordingAppendResult.Rejected, await store.AppendAsync(sessionId, withoutHeader, CancellationToken.None));

        using var other = RecordingCrypto.Seal(sessionId.ToString(), new RecordingKey { KeyId = new string('a', 32), PublicKey = key.PublicKey });
        Assert.Equal(RecordingAppendResult.Rejected, await store.AppendAsync(sessionId, Chunk(other, sessionId, 1_000, header: true), CancellationToken.None));

        using var good = RecordingCrypto.Seal(sessionId.ToString(), key);
        Assert.Equal(RecordingAppendResult.Stored, await store.AppendAsync(sessionId, Chunk(good, sessionId, 1_000, header: true), CancellationToken.None));
        var second = Chunk(good, sessionId, 1_000, header: false);
        Assert.Equal(RecordingAppendResult.Stored, await store.AppendAsync(sessionId, second, CancellationToken.None));
        Assert.Equal(RecordingAppendResult.Rejected, await store.AppendAsync(sessionId, second, CancellationToken.None)); // replayed

        // 2 MiB limit: a few large chunks fill it; the rest is dropped and audited once.
        var results = new List<RecordingAppendResult>();
        for (var i = 0; i < 4; i++)
        {
            results.Add(await store.AppendAsync(sessionId, Chunk(good, sessionId, 700_000, header: false), CancellationToken.None));
        }

        await store.CompleteAsync(sessionId);

        Assert.Equal([RecordingAppendResult.Stored, RecordingAppendResult.Stored, RecordingAppendResult.Truncated, RecordingAppendResult.Truncated], results);
        var recording = await WaitForEndedRecordingAsync(sessionId);
        Assert.True(recording.Truncated);
        Assert.True(recording.SizeBytes <= 2 * 1024 * 1024);
        Assert.True(await AuditedAsync(AuditEventTypes.RecordingTruncated));
    }

    [Fact]
    public async Task Store_RestartingAgent_CannotGetAroundTheLimits()
    {
        var store = _factory.Services.GetRequiredService<RecordingStore>();
        var key = _factory.Services.GetRequiredService<RecordingKeyStore>().Current();
        var sessionId = Guid.NewGuid();

        // The size limit (2 MiB here) counts every recording of the session: a restart starts no new budget.
        using (var first = RecordingCrypto.Seal(sessionId.ToString(), key))
        {
            Assert.Equal(RecordingAppendResult.Stored, await store.AppendAsync(sessionId, Chunk(first, sessionId, 700_000, header: true), CancellationToken.None));
            Assert.Equal(RecordingAppendResult.Stored, await store.AppendAsync(sessionId, Chunk(first, sessionId, 700_000, header: false), CancellationToken.None));
        }

        using (var restarted = RecordingCrypto.Seal(sessionId.ToString(), key))
        {
            Assert.Equal(RecordingAppendResult.Stored, await store.AppendAsync(sessionId, Chunk(restarted, sessionId, 500_000, header: true), CancellationToken.None));
            Assert.Equal(RecordingAppendResult.Truncated, await store.AppendAsync(sessionId, Chunk(restarted, sessionId, 500_000, header: false), CancellationToken.None));
        }

        // At most MaxRecordingsPerSession recordings per session.
        var other = Guid.NewGuid();
        var results = new List<RecordingAppendResult>();
        for (var i = 0; i <= RecordingStore.MaxRecordingsPerSession; i++)
        {
            using var sealer = RecordingCrypto.Seal(other.ToString(), key);
            results.Add(await store.AppendAsync(other, Chunk(sealer, other, 100, header: true), CancellationToken.None));
        }

        Assert.All(results.Take(RecordingStore.MaxRecordingsPerSession), r => Assert.Equal(RecordingAppendResult.Stored, r));
        Assert.Equal(RecordingAppendResult.Rejected, results[^1]);

        // A new session of the same agent starts fresh once the old one is over.
        await store.EndSessionAsync(other);
        using var fresh = RecordingCrypto.Seal(other.ToString(), key);
        Assert.Equal(RecordingAppendResult.Stored, await store.AppendAsync(other, Chunk(fresh, other, 100, header: true), CancellationToken.None));
        await store.EndSessionAsync(other);
        await store.EndSessionAsync(sessionId);
    }

    [Fact]
    public async Task Retention_DeletesExpiredRecordings_WithTheirFiles()
    {
        var store = _factory.Services.GetRequiredService<RecordingStore>();
        var key = _factory.Services.GetRequiredService<RecordingKeyStore>().Current();
        var sessionId = Guid.NewGuid();
        using var sealer = RecordingCrypto.Seal(sessionId.ToString(), key);
        await store.AppendAsync(sessionId, Chunk(sealer, sessionId, 100, header: true), CancellationToken.None);
        var retention = _factory.Services.GetRequiredService<RecordingRetention>();

        Assert.Equal(0, await retention.DeleteExpiredAsync(CancellationToken.None));
        _time.Advance(TimeSpan.FromDays(31));
        Assert.Equal(0, await retention.DeleteExpiredAsync(CancellationToken.None)); // still being written
        await store.CompleteAsync(sessionId);
        var recording = await WaitForEndedRecordingAsync(sessionId);
        Assert.Equal(1, await retention.DeleteExpiredAsync(CancellationToken.None));

        Assert.False(File.Exists(PathOf(recording)));
        Assert.True(await AuditedAsync(AuditEventTypes.RecordingDeleted));
    }

    [Fact]
    public async Task Retention_DeletesOldFilesThatAreNotInTheDatabase_ButNotRecentOnes()
    {
        var folder = _factory.Services.GetRequiredService<DataDirectory>().RecordingsPath;
        var (old, recent, other) = (Path.Combine(folder, "old.mkrec"), Path.Combine(folder, "recent.mkrec"), Path.Combine(folder, "notes.txt"));
        foreach (var (file, days) in new[] { (old, 31), (recent, 29), (other, 365) })
        {
            await File.WriteAllTextAsync(file, "x");
            File.SetLastWriteTimeUtc(file, _time.GetUtcNow().UtcDateTime.AddDays(-days));
        }

        await _factory.Services.GetRequiredService<RecordingRetention>().DeleteExpiredAsync(CancellationToken.None);

        Assert.False(File.Exists(old)); // the database was restored without it a month ago
        Assert.True(File.Exists(recent)); // the right database may still come back
        Assert.True(File.Exists(other));
    }

    [Fact]
    public async Task Library_PlaysBackTheTimelineAndStills_AuditsViewing_AndDeletes()
    {
        var store = _factory.Services.GetRequiredService<RecordingStore>();
        var key = _factory.Services.GetRequiredService<RecordingKeyStore>().Current();
        var library = _factory.Services.GetRequiredService<RecordingLibrary>();
        var sessionId = Guid.NewGuid();
        using var sealer = RecordingCrypto.Seal(sessionId.ToString(), key);
        var entries = new[]
        {
            new RecordingEntry { OffsetMs = 0, Event = new RecordedEvent { Kind = "viewer_joined", Detail = "Sam" } },
            new RecordingEntry { OffsetMs = 500, Screen = new RecordedScreen { Width = 64, Height = 48, Jpeg = ByteString.CopyFrom(0xFF, 0xD8, 1) } },
            new RecordingEntry { OffsetMs = 900, Chat = new RecordedChat { Author = "Sam", FromSupporter = true, Text = "Hi" } },
            new RecordingEntry { OffsetMs = 1500, Screen = new RecordedScreen { Width = 64, Height = 48, Jpeg = ByteString.CopyFrom(0xFF, 0xD8, 2) } },
        };
        foreach (var entry in entries)
        {
            var (sequence, ciphertext) = sealer.Seal(entry.ToByteArray());
            var data = new RecordingData { SessionId = sessionId.ToString(), Sequence = sequence, Ciphertext = ByteString.CopyFrom(ciphertext), Header = sequence == 1 ? sealer.Header : null };
            Assert.Equal(RecordingAppendResult.Stored, await store.AppendAsync(sessionId, data, CancellationToken.None));
        }

        await store.CompleteAsync(sessionId);
        var recording = await WaitForEndedRecordingAsync(sessionId);
        var admin = Guid.NewGuid();

        var timeline = await library.ReadTimelineAsync(recording.Id, admin, "192.0.2.1");

        Assert.NotNull(timeline);
        Assert.Equal([0L, 500L, 900L, 1500L], timeline.Select(i => i.OffsetMs));
        Assert.Equal(("Sam", "Hi"), (timeline[2].Who, timeline[2].Text));
        Assert.Equal(("Sam", "viewer_joined"), (timeline[0].Who, timeline[0].Text));
        Assert.Equal([0xFF, 0xD8, 2], await library.ReadStillAsync(recording.Id, timeline[3].StillPosition!.Value));
        Assert.Null(await library.ReadStillAsync(recording.Id, timeline[3].StillPosition!.Value + 1)); // not a chunk start
        Assert.Null(await library.ReadStillAsync(recording.Id, 0)); // the first chunk is an event, not a still
        Assert.Null(await library.ReadStillAsync(recording.Id, -1));
        Assert.Null(await library.ReadStillAsync(Guid.NewGuid(), 0));
        Assert.True(await AuditedAsync(AuditEventTypes.RecordingViewed));

        Assert.Equal(RecordingDeleteResult.Deleted, await library.DeleteAsync(recording.Id, admin));
        Assert.False(File.Exists(PathOf(recording)));
        Assert.Null(await library.ReadTimelineAsync(recording.Id, admin, null));
        Assert.Empty(await library.ListAsync());
        Assert.Equal(RecordingDeleteResult.NotFound, await library.DeleteAsync(recording.Id, admin));
    }

    [Fact]
    public async Task Library_DeletingAnEarlierRecording_LeavesTheRunningOneOfTheSessionAlone()
    {
        var store = _factory.Services.GetRequiredService<RecordingStore>();
        var key = _factory.Services.GetRequiredService<RecordingKeyStore>().Current();
        var library = _factory.Services.GetRequiredService<RecordingLibrary>();
        var session = await CreateSessionAsync();
        using var first = RecordingCrypto.Seal(session.SessionId.ToString(), key);
        await store.AppendAsync(session.SessionId, Chunk(first, session.SessionId, 100, header: true), CancellationToken.None);
        using var restarted = RecordingCrypto.Seal(session.SessionId.ToString(), key);
        await store.AppendAsync(session.SessionId, Chunk(restarted, session.SessionId, 100, header: true), CancellationToken.None);

        var recordings = await library.ListAsync();
        var running = Assert.Single(recordings, r => r.IsRunning);
        var earlier = Assert.Single(recordings, r => !r.IsRunning);
        Assert.True(running.SizeBytes > 0); // the size so far, not 0 until the end
        Assert.Equal(("recording test", "Sam Supporter"), (running.CustomerLabel, running.SupporterName));

        Assert.Equal(RecordingDeleteResult.Running, await library.DeleteAsync(running.Recording.Id, Guid.NewGuid()));
        Assert.Equal(RecordingDeleteResult.Deleted, await library.DeleteAsync(earlier.Recording.Id, Guid.NewGuid()));

        Assert.Equal(RecordingAppendResult.Stored, await store.AppendAsync(session.SessionId, Chunk(restarted, session.SessionId, 100, header: false), CancellationToken.None));
        await store.EndSessionAsync(session.SessionId);
        Assert.False(Assert.Single(await library.ListAsync()).IsRunning);
    }

    [Fact]
    public async Task Store_RecordingLeftOpenByACrash_IsClosedAtTheNextStart()
    {
        var sessionId = Guid.NewGuid();
        var recording = new Recording
        {
            Id = Guid.NewGuid(),
            SessionId = sessionId,
            FileName = "crashed.mkrec",
            KeyId = new string('a', 32),
            CreatedAt = _time.GetUtcNow().AddHours(-1),
            ExpiresAt = _time.GetUtcNow().AddDays(30),
        };
        var missing = new Recording
        {
            Id = Guid.NewGuid(),
            SessionId = Guid.NewGuid(),
            FileName = "gone.mkrec",
            KeyId = recording.KeyId,
            CreatedAt = recording.CreatedAt,
            ExpiresAt = recording.ExpiresAt,
        };
        var content = new byte[1234];
        await File.WriteAllBytesAsync(PathOf(recording), content);
        await using (var db = await _factory.Services.GetRequiredService<IDbContextFactory<MkitsDbContext>>().CreateDbContextAsync())
        {
            db.Recordings.AddRange(recording, missing);
            await db.SaveChangesAsync();
        }

        var store = _factory.Services.GetRequiredService<RecordingStore>();
        Assert.Equal(2, await store.CloseInterruptedAsync());
        Assert.Equal(0, await store.CloseInterruptedAsync());

        var closed = await WaitForEndedRecordingAsync(sessionId);
        Assert.Equal(content.Length, closed.SizeBytes);
        Assert.True(closed.Truncated);
        Assert.True(closed.EndedAt > closed.CreatedAt);
        Assert.Equal(missing.CreatedAt, (await WaitForEndedRecordingAsync(missing.SessionId)).EndedAt);
    }

    [Theory]
    [InlineData("/admin/recordings")]
    [InlineData("/admin/recordings/0192f0c4-1c2d-7a3b-8000-000000000002/stills/0")]
    public async Task RecordingPages_Anonymous_RedirectToLogin(string path)
    {
        using var client = _factory.CreateClient(new Microsoft.AspNetCore.Mvc.Testing.WebApplicationFactoryClientOptions { AllowAutoRedirect = false });

        using var response = await client.GetAsync(new Uri(path, UriKind.Relative));

        Assert.Equal(System.Net.HttpStatusCode.Redirect, response.StatusCode);
        Assert.Contains("/account/login", response.Headers.Location?.ToString(), StringComparison.Ordinal);
    }

    [Fact]
    public void KeyStore_KeepsItsKey_AndFindsOnlyValidIds()
    {
        var keys = _factory.Services.GetRequiredService<RecordingKeyStore>();
        var current = keys.Current();

        using var found = keys.Find(current.KeyId);
        var again = new RecordingKeyStore(_factory.Services.GetRequiredService<DataDirectory>()).Current();

        Assert.NotNull(found);
        Assert.Equal(current.PublicKey, ByteString.CopyFrom(found.ExportSubjectPublicKeyInfo()));
        Assert.Equal(current.KeyId, again.KeyId);
        Assert.Null(keys.Find("../../etc/passwd"));
        Assert.Null(keys.Find(new string('0', 32)));
        if (!OperatingSystem.IsWindows())
        {
            var file = Path.Combine(_factory.DataDirectory, "keys", "recording", current.KeyId + ".pem");
            Assert.Equal(UnixFileMode.UserRead | UnixFileMode.UserWrite, File.GetUnixFileMode(file));
        }
    }

    [Fact]
    public void KeyStore_HalfWrittenKeyFile_DoesNotStopFurtherRecordings()
    {
        var folder = Path.Combine(_factory.DataDirectory, "keys", "recording");
        Directory.CreateDirectory(folder);
        var damaged = new string('b', 32);
        File.WriteAllText(Path.Combine(folder, damaged + ".pem"), "-----BEGIN PRIVATE KEY-----\nMIGH");
        File.WriteAllText(Path.Combine(folder, new string('c', 32) + ".pem"), string.Empty);
        var data = _factory.Services.GetRequiredService<DataDirectory>();

        var created = new RecordingKeyStore(data).Current();

        Assert.NotEqual(damaged, created.KeyId);
        Assert.Equal(created.KeyId, new RecordingKeyStore(data).Current().KeyId); // the good one is found again
        Assert.Null(new RecordingKeyStore(data).Find(damaged));
        Assert.Empty(Directory.GetFiles(folder, "*.tmp"));
    }

    [Fact]
    public async Task Store_LowOnDiskSpace_StopsTheRecordingForGood()
    {
        var store = _factory.Services.GetRequiredService<RecordingStore>();
        var key = _factory.Services.GetRequiredService<RecordingKeyStore>().Current();
        var sessionId = Guid.NewGuid();
        using var sealer = RecordingCrypto.Seal(sessionId.ToString(), key);
        Assert.Equal(RecordingAppendResult.Stored, await store.AppendAsync(sessionId, Chunk(sealer, sessionId, 1_000, header: true), CancellationToken.None));

        _disk.Low = true;
        Assert.Equal(RecordingAppendResult.Truncated, await store.AppendAsync(sessionId, Chunk(sealer, sessionId, 1_000, header: false), CancellationToken.None));

        // Space comes back: the recording stays stopped (the room was meant for the database).
        _disk.Low = false;
        Assert.Equal(RecordingAppendResult.Truncated, await store.AppendAsync(sessionId, Chunk(sealer, sessionId, 1_000, header: false), CancellationToken.None));

        await store.EndSessionAsync(sessionId);
        var recording = await WaitForEndedRecordingAsync(sessionId);
        Assert.True(recording.Truncated);
        await using var db = await _factory.Services.GetRequiredService<IDbContextFactory<MkitsDbContext>>().CreateDbContextAsync();
        var truncated = await db.AuditEvents.SingleAsync(e => e.EventType == AuditEventTypes.RecordingTruncated && e.TargetId == recording.Id.ToString());
        Assert.Contains("disk_space", truncated.Details, StringComparison.Ordinal);
    }

    private static RecordingData Chunk(RecordingSealer sealer, Guid sessionId, int size, bool header)
    {
        var entry = new RecordingEntry { Screen = new RecordedScreen { Jpeg = ByteString.CopyFrom(new byte[size]) } }.ToByteArray();
        var (sequence, ciphertext) = sealer.Seal(entry);
        return new RecordingData { SessionId = sessionId.ToString(), Sequence = sequence, Ciphertext = ByteString.CopyFrom(ciphertext), Header = header ? sealer.Header : null };
    }

    private static Task SendAsync(TestPeer agent, RecordingSealer sealer, string sessionId, string text, bool header)
    {
        var (sequence, ciphertext) = sealer.Seal(new RecordingEntry { Chat = new RecordedChat { Author = "Customer", Text = text } }.ToByteArray());
        return agent.SendAsync(new Frame
        {
            RecordingData = new RecordingData { SessionId = sessionId, Sequence = sequence, Ciphertext = ByteString.CopyFrom(ciphertext), Header = header ? sealer.Header : null },
        });
    }

    private List<string> ReadChats(Recording recording, string sessionId)
    {
        var bytes = File.ReadAllBytes(PathOf(recording));
        var chats = new List<string>();
        RecordingOpener? opener = null;
        using var key = _factory.Services.GetRequiredService<RecordingKeyStore>().Find(recording.KeyId)!;
        for (var offset = 0; offset < bytes.Length;)
        {
            var length = BinaryPrimitives.ReadInt32LittleEndian(bytes.AsSpan(offset));
            var data = RecordingData.Parser.ParseFrom(bytes.AsSpan(offset + 4, length));
            offset += 4 + length;
            opener ??= RecordingCrypto.Open(sessionId, data.Header, key);
            chats.Add(RecordingEntry.Parser.ParseFrom(opener.Open(data.Sequence, data.Ciphertext.Span)!).Chat.Text);
        }

        opener?.Dispose();
        return chats;
    }

    private async Task<Recording> WaitForEndedRecordingAsync(Guid sessionId)
    {
        for (var i = 0; i < 100; i++)
        {
            await using var db = await _factory.Services.GetRequiredService<IDbContextFactory<MkitsDbContext>>().CreateDbContextAsync();
            if (await db.Recordings.SingleOrDefaultAsync(r => r.SessionId == sessionId && r.EndedAt != null) is { } recording)
            {
                return recording;
            }

            await Task.Delay(50);
        }

        throw new TimeoutException("The recording was not completed.");
    }

    private async Task<bool> AuditedAsync(string eventType)
    {
        await using var db = await _factory.Services.GetRequiredService<IDbContextFactory<MkitsDbContext>>().CreateDbContextAsync();
        return await db.AuditEvents.AnyAsync(e => e.EventType == eventType);
    }

    private string PathOf(Recording recording) => Path.Combine(_factory.DataDirectory, "recordings", recording.FileName);

    private async Task<CreatedSession> CreateSessionAsync()
    {
        var result = await _factory.Services.GetRequiredService<SessionService>().CreateAdHocAsync(_supporterId, "recording test");
        return Assert.IsType<CreatedSession>(result.Session);
    }
}
