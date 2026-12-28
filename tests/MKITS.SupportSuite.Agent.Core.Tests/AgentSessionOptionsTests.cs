// SPDX-License-Identifier: AGPL-3.0-only
// Copyright (C) MK-ITSolutions and contributors

using MKITS.SupportSuite.Agent.Core.Sessions;
using MKITS.SupportSuite.Common.Protocol;
using MKITS.SupportSuite.Common.Protocol.V0;
using MKITS.SupportSuite.Common.Sessions;

namespace MKITS.SupportSuite.Agent.Core.Tests;

public sealed class AgentSessionOptionsTests
{
    [Theory]
    [InlineData(ErrorCodes.CodeInvalid, true)]
    [InlineData(ErrorCodes.CodeExpired, true)]
    [InlineData(ErrorCodes.CodeUsed, true)] // started twice, or again after closing it
    [InlineData(ErrorCodes.SessionEnded, true)] // ended before the client got in
    [InlineData(ErrorCodes.AuthFailed, true)] // resume refused, e.g. after a server restart
    [InlineData(ErrorCodes.IpBlocked, false)] // a new code would not help
    [InlineData(ErrorCodes.ProtocolMismatch, false)]
    [InlineData(null, false)]
    public void NeedsNewCode_WhenOnlyANewCodeHelps(string? errorCode, bool expected)
    {
        Assert.Equal(expected, AgentSessionOptions.NeedsNewCode(errorCode));
    }

    [Fact]
    public void ServerText_IsWhatTheConnectDialogsTake()
    {
        Assert.Equal("support.example.com", AgentSessionOptions.ServerText(new Uri("https://support.example.com/")));
        Assert.Equal("support.example.com:8443", AgentSessionOptions.ServerText(new Uri("https://support.example.com:8443/")));
    }

    [Fact]
    public void WithCode_KeepsEverythingButTheCode()
    {
        var options = AgentSessionOptions.FromTarget(
            new AdHocClientTarget("support.example.com", 8443, "12345678"), new MachineInfo { MachineName = "PC-1" }, "windows");

        var next = options.WithCode("87654321");

        Assert.Equal("87654321", next.Code);
        Assert.Equal(options.ServerUri, next.ServerUri);
        Assert.Same(options.Machine, next.Machine);
        Assert.Equal(options.Platform, next.Platform);
        Assert.Equal(options.ReconnectWindow, next.ReconnectWindow);
    }
}
