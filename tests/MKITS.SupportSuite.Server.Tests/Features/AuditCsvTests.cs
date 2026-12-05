// SPDX-License-Identifier: AGPL-3.0-only
// Copyright (C) MK-ITSolutions and contributors

using MKITS.SupportSuite.Server.Features.Audit;

namespace MKITS.SupportSuite.Server.Tests.Features;

public sealed class AuditCsvTests
{
    [Theory]
    [InlineData(null, "")]
    [InlineData("", "")]
    [InlineData("auth.login_failed", "auth.login_failed")]
    [InlineData("a,b", "\"a,b\"")]
    [InlineData("say \"hi\"", "\"say \"\"hi\"\"\"")]
    [InlineData("two\nlines", "\"two\nlines\"")]
    [InlineData("=1+1", "'=1+1")]
    [InlineData("+49 30", "'+49 30")]
    [InlineData("-x", "'-x")]
    [InlineData("@SUM(A1)", "'@SUM(A1)")]
    [InlineData(" =1+1", "' =1+1")]
    [InlineData("\n=1+1", "\"'\n=1+1\"")]
    [InlineData("\t", "'\t")]
    [InlineData("a=b", "a=b")]
    [InlineData("=HYPERLINK(\"x\",\"y\")", "\"'=HYPERLINK(\"\"x\"\",\"\"y\"\")\"")]
    public void Field_QuotesAndDefusesFormulas(string? value, string expected) =>
        Assert.Equal(expected, AuditCsv.Field(value));

    [Fact]
    public void Line_HasAllColumns_UtcTime_HexHashes_AndUserNames()
    {
        var entry = new AuditEvent
        {
            Id = 42,
            Timestamp = new DateTimeOffset(2026, 12, 5, 2, 3, 4, 567, TimeSpan.FromHours(1)),
            ActorType = AuditActorType.User,
            ActorId = "u1",
            Ip = "192.0.2.7",
            EventType = AuditEventTypes.UserChanged,
            TargetType = "user",
            TargetId = "u2",
            Details = "{}",
            PreviousHash = [0x00, 0xAB],
            Hash = [0xFF, 0x01],
        };

        var line = AuditCsv.Line(entry, id => id == "u1" ? "alice" : null);

        Assert.Equal("42,2026-12-05T01:03:04.567Z,user.changed,User,u1,alice,192.0.2.7,user,u2,,00ab,ff01\r\n", line);
        Assert.Equal(AuditCsv.Header.Split(',').Length, line.TrimEnd().Split(',').Length);
    }

    [Fact]
    public void Line_DoesNotResolveNamesForNonUserActors()
    {
        var entry = new AuditEvent { Id = 1, ActorType = AuditActorType.Device, ActorId = "u1", EventType = "x", PreviousHash = [], Hash = [] };

        Assert.DoesNotContain("alice", AuditCsv.Line(entry, _ => "alice"), StringComparison.Ordinal);
    }
}
