// SPDX-License-Identifier: AGPL-3.0-only
// Copyright (C) MK-ITSolutions and contributors

using System.Net.WebSockets;
using Microsoft.Extensions.Logging;
using MKITS.SupportSuite.Agent.Core.Devices;
using MKITS.SupportSuite.Agent.Core.Logging;
using MKITS.SupportSuite.Agent.Core.Sessions;
using MKITS.SupportSuite.Common.Protocol.V0;
using MKITS.SupportSuite.Common.Transport;

namespace MKITS.SupportSuite.Agent.Core.Tests;

public sealed class AgentLoggingTests
{
    [Fact]
    public void Lines_HaveLevelCategoryAndExceptionText_BelowTheMinimumNothing()
    {
        var lines = new List<string>();
        using var logs = new LineLoggerProvider(lines.Add, LogLevel.Information, timestamps: false);
        var logger = logs.CreateLogger("MKITS.SupportSuite.Agent.Core.Devices.DeviceAgent");

        logger.ViewerReady("hidden"); // Debug
        logger.Connected("support.example.test");
        logger.ConnectFailed(new Uri("wss://support.example.test/ws/agent"), new IOException("connection reset"));

        Assert.Equal(
            ["INFO DeviceAgent: Connected to support.example.test", "WARN DeviceAgent: Cannot connect to wss://support.example.test/ws/agent (IOException: connection reset)"],
            lines);
    }

    [Fact]
    public void Timestamps_AreUtc_AndAFailingSinkIsIgnored()
    {
        var lines = new List<string>();
        var time = new FixedTime(new DateTimeOffset(2026, 11, 4, 12, 30, 5, TimeSpan.FromHours(1)));
        using var logs = new LineLoggerProvider(lines.Add, timeProvider: time);
        logs.CreateLogger("X").EnrollmentRefused("AUTH_FAILED");
        Assert.Equal("2026-11-04 11:30:05Z ERROR X: Enrollment refused: AUTH_FAILED", Assert.Single(lines));

        using var broken = new LineLoggerProvider(_ => throw new IOException("disk full"));
        broken.CreateLogger("X").EnrollmentRefused("AUTH_FAILED"); // must not throw
        using var closed = new LineLoggerProvider(_ => throw new InvalidOperationException("stream closed"));
        closed.CreateLogger("X").EnrollmentRefused("AUTH_FAILED");
        Assert.Throws<NotSupportedException>(() => broken.AddProvider(broken));
    }

    [Theory]
    [InlineData("debug", LogLevel.Debug)]
    [InlineData("Warning", LogLevel.Warning)]
    [InlineData(null, LogLevel.Information)]
    [InlineData("", LogLevel.Information)]
    [InlineData("2", LogLevel.Information)] // numbers are not accepted – only names
    [InlineData("verbose", LogLevel.Information)]
    public void ParseLevel_AcceptsNamesOnly(string? value, LogLevel expected)
    {
        Assert.Equal(expected, LineLoggerProvider.ParseLevel(value));
    }

    [Fact]
    public async Task DeviceAgent_ConnectionFailure_IsLoggedWithTheReason()
    {
        var lines = new System.Collections.Concurrent.ConcurrentQueue<string>();
        using var logs = new LineLoggerProvider(lines.Enqueue, timestamps: false);
        using var stop = new CancellationTokenSource(TimeSpan.FromSeconds(10));
        var options = new DeviceAgentOptions
        {
            ServerUri = new Uri("https://support.example.test"),
            EnrollmentToken = "token-never-logged",
            Machine = new MachineInfo { MachineName = "pc", OsName = "Test", OsVersion = "1" },
            Platform = "linux",
            MinReconnectDelay = TimeSpan.FromMinutes(5),
            LoggerFactory = logs,
        };
        await using var agent = new DeviceAgent(options, new FailingConnector(stop), new EmptyStore(), new SilentUi(), []);

        await agent.RunAsync(stop.Token);

        var line = Assert.Single(lines);
        Assert.StartsWith("WARN DeviceAgent: Cannot connect to wss://support.example.test/ws/agent", line, StringComparison.Ordinal);
        Assert.Contains("WebSocketException", line, StringComparison.Ordinal);
        Assert.DoesNotContain("token-never-logged", line, StringComparison.Ordinal);
    }

    [Fact]
    public async Task DeviceAgent_ConnectionThatDropsBeforeTheAnswer_IsNotLoggedAsAVersionProblem()
    {
        var lines = new System.Collections.Concurrent.ConcurrentQueue<string>();
        using var logs = new LineLoggerProvider(lines.Enqueue, timestamps: false);
        using var stop = new CancellationTokenSource(TimeSpan.FromSeconds(10));
        var options = new DeviceAgentOptions
        {
            ServerUri = new Uri("https://support.example.test"),
            EnrollmentToken = "token",
            Machine = new MachineInfo { MachineName = "pc", OsName = "Test", OsVersion = "1" },
            Platform = "linux",
            MinReconnectDelay = TimeSpan.FromMinutes(5),
            LoggerFactory = logs,
        };
        await using var agent = new DeviceAgent(options, new DroppingConnector(stop), new EmptyStore(), new SilentUi(), []);

        await agent.RunAsync(stop.Token);

        var line = Assert.Single(lines);
        Assert.Equal("WARN DeviceAgent: The connection to wss://support.example.test/ws/agent ended before the server answered", line);
    }

    [Fact]
    public async Task DeviceAgent_ConnectionThatBreaksWhileSending_IsLogged_AndDoesNotEndTheAgent()
    {
        // A send that throws used to escape RunAsync: the Windows service stopped with "agent failed", the ad-hoc window crashed.
        var lines = new System.Collections.Concurrent.ConcurrentQueue<string>();
        using var logs = new LineLoggerProvider(lines.Enqueue, timestamps: false);
        using var stop = new CancellationTokenSource(TimeSpan.FromSeconds(10));
        var options = new DeviceAgentOptions
        {
            ServerUri = new Uri("https://support.example.test"),
            EnrollmentToken = "token",
            Machine = new MachineInfo { MachineName = "pc", OsName = "Test", OsVersion = "1" },
            Platform = "linux",
            MinReconnectDelay = TimeSpan.FromMinutes(5),
            LoggerFactory = logs,
        };
        await using var agent = new DeviceAgent(options, new BrokenConnector(stop), new EmptyStore(), new SilentUi(), []);

        Assert.Equal(DeviceAgentStopReason.Cancelled, await agent.RunAsync(stop.Token));

        Assert.Equal("WARN DeviceAgent: The connection to wss://support.example.test/ws/agent ended before the server answered", Assert.Single(lines));
    }

    [Fact]
    public async Task DeviceAgent_ConnectionThatBreaksWhileAnsweringAPing_ReconnectsInsteadOfStopping()
    {
        // A Pong that cannot be sent used to throw out of RunAsync: the Windows service stopped with "agent failed".
        using var stop = new CancellationTokenSource(TimeSpan.FromSeconds(10));
        var connections = 0;
        var connector = new ScriptConnector(() =>
        {
            switch (Interlocked.Increment(ref connections))
            {
                case 1: // enrollment
                    return ScriptedStream.ClientAsync(
                        writesFail: false,
                        new Frame { HelloAck = new HelloAck { Nonce = Google.Protobuf.ByteString.CopyFrom(new byte[32]) } },
                        new Frame { AuthResult = new AuthResult { Ok = true, PeerId = Guid.NewGuid().ToString() } });
                case 2: // the device's connection: the Pong fails
                    return ScriptedStream.ClientAsync(
                        writesFailAfter: 3,
                        new Frame { HelloAck = new HelloAck { Nonce = Google.Protobuf.ByteString.CopyFrom(new byte[32]) } },
                        new Frame { AuthResult = new AuthResult { Ok = true, PeerId = "device" } },
                        new Frame { Ping = new Ping { TimestampMs = 1 } });
                default:
                    stop.Cancel();
                    return ScriptedStream.ClientAsync(writesFail: true);
            }
        });
        var options = new DeviceAgentOptions
        {
            ServerUri = new Uri("https://support.example.test"),
            EnrollmentToken = "token",
            Machine = new MachineInfo { MachineName = "pc", OsName = "Test", OsVersion = "1" },
            Platform = "linux",
            MinReconnectDelay = TimeSpan.FromMilliseconds(10),
        };
        await using var agent = new DeviceAgent(options, connector, new EmptyStore(), new SilentUi(), []);

        Assert.Equal(DeviceAgentStopReason.Cancelled, await agent.RunAsync(stop.Token));
        Assert.True(connections >= 3); // it reconnected after the broken connection
    }

    private sealed class ScriptConnector(Func<Task<WebSocket>> next) : IWebSocketConnector
    {
        public Task<WebSocket> ConnectAsync(Uri uri, CancellationToken cancellationToken) => next();
    }

    /// <summary>Connects, but every write fails (the connection broke).</summary>
    private sealed class BrokenConnector(CancellationTokenSource stop) : IWebSocketConnector
    {
        public Task<WebSocket> ConnectAsync(Uri uri, CancellationToken cancellationToken)
        {
            stop.CancelAfter(TimeSpan.FromMilliseconds(200));
            return ScriptedStream.ClientAsync(writesFail: true);
        }
    }

    /// <summary>Connects, but the stream ends before any answer (a proxy or load balancer cutting the connection).</summary>
    private sealed class DroppingConnector(CancellationTokenSource stop) : IWebSocketConnector
    {
        public Task<WebSocket> ConnectAsync(Uri uri, CancellationToken cancellationToken)
        {
            stop.CancelAfter(TimeSpan.FromMilliseconds(200));
            return Task.FromResult(WebSocket.CreateFromStream(new MemoryStream(), new WebSocketCreationOptions()));
        }
    }

    private sealed class FixedTime(DateTimeOffset now) : TimeProvider
    {
        public override DateTimeOffset GetUtcNow() => now.ToUniversalTime();
    }

    /// <summary>Fails like an unreachable server, then stops the agent (it would wait for the retry).</summary>
    [Fact]
    public async Task DeviceAgent_NetworkChanged_CutsTheReconnectWaitShort()
    {
        // Without the network notice the second attempt would come after the five-minute delay.
        using var stop = new CancellationTokenSource(TimeSpan.FromSeconds(30));
        var options = new DeviceAgentOptions
        {
            ServerUri = new Uri("https://support.example.test"),
            EnrollmentToken = "token",
            Machine = new MachineInfo { MachineName = "pc", OsName = "Test", OsVersion = "1" },
            Platform = "linux",
            MinReconnectDelay = TimeSpan.FromMinutes(5),
        };
        var connector = new CountingConnector();
        await using var agent = new DeviceAgent(options, connector, new EmptyStore(), new SilentUi(), []);
        var running = agent.RunAsync(stop.Token);

        await connector.FirstAttempt.Task.WaitAsync(TimeSpan.FromSeconds(10));
        for (var i = 0; i < 200 && !connector.SecondAttempt.Task.IsCompleted; i++)
        {
            agent.NetworkChanged(); // the agent may not be waiting yet: say it again until it tried
            await Task.Delay(20);
        }

        await connector.SecondAttempt.Task.WaitAsync(TimeSpan.FromSeconds(10));
        await stop.CancelAsync();
        Assert.Equal(DeviceAgentStopReason.Cancelled, await running);
    }

    private sealed class CountingConnector : IWebSocketConnector
    {
        private int _attempts;

        public TaskCompletionSource FirstAttempt { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);

        public TaskCompletionSource SecondAttempt { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);

        public Task<WebSocket> ConnectAsync(Uri uri, CancellationToken cancellationToken)
        {
            (Interlocked.Increment(ref _attempts) == 1 ? FirstAttempt : SecondAttempt).TrySetResult();
            throw new WebSocketException("Unable to connect to the remote server");
        }
    }

    private sealed class FailingConnector(CancellationTokenSource stop) : IWebSocketConnector
    {
        public Task<WebSocket> ConnectAsync(Uri uri, CancellationToken cancellationToken)
        {
            stop.CancelAfter(TimeSpan.FromMilliseconds(100));
            throw new WebSocketException("Unable to connect to the remote server");
        }
    }

    private sealed class EmptyStore : IDeviceIdentityStore
    {
        public DeviceIdentity? Load() => null;

        public void Save(DeviceIdentity identity)
        {
        }

        public void Delete()
        {
        }
    }

    private sealed class SilentUi : IAgentUserInterface
    {
        public Task<bool> RequestConsentAsync(ConsentPrompt prompt, CancellationToken cancellationToken) => Task.FromResult(false);

        public void OnStatusChanged(AgentStatus status, string? detail)
        {
        }

        public void OnSupportersChanged(IReadOnlyList<string> displayNames)
        {
        }

        public void OnSecurityCode(string supporterDisplayName, string securityCode)
        {
        }
    }
}
