// SPDX-License-Identifier: AGPL-3.0-only
// Copyright (C) MK-ITSolutions and contributors

using System.Net;
using System.Text;
using Microsoft.Extensions.Logging.Abstractions;
using MKITS.SupportSuite.Server.Features.Audit;
using MKITS.SupportSuite.Server.Features.ServerUpdates;
using MKITS.SupportSuite.Server.Tests.TestSupport;

namespace MKITS.SupportSuite.Server.Tests.Features;

public sealed class ServerUpdateCheckTests : IDisposable
{
    private readonly TestDatabase _database = new();
    private readonly ManualTimeProvider _time = new();
    private readonly AuditLog _auditLog;
    private readonly RecordingNotificationOutbox _outbox = new();
    private readonly FeedHandler _feed = new();

    public ServerUpdateCheckTests() => _auditLog = new AuditLog(_database, _time);

    public void Dispose()
    {
        _auditLog.Dispose();
        _database.Dispose();
        _feed.Dispose();
    }

    [Theory]
    [InlineData("v0.2.0", "0.1.0+abc", true)]
    [InlineData("v0.1.1", "0.1.0", true)]
    [InlineData("v0.1.0", "0.1.0-dev+abc", true)] // a development build learns about the release
    [InlineData("v0.1.0", "0.1.0+abc", false)] // the same version
    [InlineData("v0.1.0", "0.2.0-dev", false)] // older than this build
    [InlineData("v1.0.0-rc.1", "0.9.0", false)] // pre-releases are not announced
    [InlineData("latest", "0.1.0", false)] // not a version
    public async Task Check_ReportsOnlyANewerRelease(string tag, string running, bool reported)
    {
        _feed.Answer(Release(tag));

        var result = await Create(running).CheckAsync(CancellationToken.None);

        Assert.Equal(reported, result is not null);
        Assert.Equal(reported ? 1 : 0, _outbox.Items.Count);
    }

    [Fact]
    public async Task Check_ReportsEachReleaseOnce_EvenAfterARestart()
    {
        _feed.Answer(Release("v0.2.0"));
        Assert.NotNull(await Create("0.1.0").CheckAsync(CancellationToken.None));
        var notice = Assert.Single(_outbox.Items);
        Assert.Equal("Mail_ServerUpdate_Subject", notice.SubjectKey);
        Assert.Equal("0.2.0|0.1.0|https://github.com/MK-ITS/MKITS-SupportSuite/releases/tag/v0.2.0", string.Join('|', notice.Arguments));

        Assert.Null(await Create("0.1.0").CheckAsync(CancellationToken.None)); // a new instance: recorded in the audit log
        Assert.Single(_outbox.Items);

        _feed.Answer(Release("v0.3.0"));
        Assert.NotNull(await Create("0.1.0").CheckAsync(CancellationToken.None));
        Assert.Equal(2, _outbox.Items.Count);
    }

    [Fact]
    public async Task Check_TakesNothingButTheVersionFromTheAnswer()
    {
        // The link in the e-mail is built from the official repository, never copied from the internet.
        _feed.Answer("""{"tag_name":"v9.9.9","html_url":"https://evil.example/phish","prerelease":false,"draft":false}""");

        await Create("0.1.0").CheckAsync(CancellationToken.None);

        Assert.DoesNotContain(Assert.Single(_outbox.Items).Arguments, a => a.Contains("evil", StringComparison.Ordinal));
    }

    [Fact]
    public async Task Check_Disabled_DoesNotAsk()
    {
        _feed.Answer(Release("v9.0.0"));

        Assert.Null(await Create("0.1.0", new ServerUpdateOptions { CheckForServerUpdates = false }).CheckAsync(CancellationToken.None));
        Assert.Equal(0, _feed.Requests);
    }

    [Fact]
    public async Task Check_BadAnswers_ReportNothing()
    {
        _feed.Answer("not json at all", HttpStatusCode.OK);
        await Assert.ThrowsAnyAsync<Exception>(() => Create("0.1.0").CheckAsync(CancellationToken.None)); // logged by the loop
        _feed.Answer("""{"message":"API rate limit exceeded"}""", HttpStatusCode.Forbidden);
        Assert.Null(await Create("0.1.0").CheckAsync(CancellationToken.None));
        _feed.Answer("""{"tag_name":"v9.9.9","draft":true}""");
        Assert.Null(await Create("0.1.0").CheckAsync(CancellationToken.None));
        _feed.Answer("{\"tag_name\":\"v9.9.9\",\"body\":\"" + new string('x', 300_000) + "\"}");
        Assert.Null(await Create("0.1.0").CheckAsync(CancellationToken.None)); // too large: not even read

        Assert.Empty(_outbox.Items);
    }

    [Theory]
    [InlineData(0, 0, false)]
    [InlineData(45, 0, false)]
    [InlineData(90, 0, true)]
    [InlineData(-90, 0, true)]
    [InlineData(600, 600, false)] // ten minutes old, from a cache
    public async Task Check_ReportsAWrongServerClock(int secondsAhead, int age, bool reported)
    {
        _feed.Answer(Release("v0.1.0"));
        _feed.Date = _time.GetUtcNow().AddSeconds(-secondsAhead);
        _feed.Age = TimeSpan.FromSeconds(age);

        await Create("0.1.0").CheckAsync(CancellationToken.None);

        Assert.Equal(reported ? ["Mail_ClockWrong_Subject"] : [], _outbox.Items.Select(i => i.SubjectKey));
    }

    [Fact]
    public async Task Check_WrongServerClock_IsReportedAlsoWhenTheFeedRefuses()
    {
        _feed.Answer("{}", HttpStatusCode.Forbidden);
        _feed.Date = new DateTimeOffset(2026, 10, 1, 12, 5, 0, TimeSpan.Zero); // the test's clock says 12:00

        await Create("0.1.0").CheckAsync(CancellationToken.None);

        Assert.Equal(["2026-10-01 12:00:00 UTC", "2026-10-01 12:05:00 UTC"], Assert.Single(_outbox.Items).Arguments);
    }

    [Theory]
    [InlineData("0.1.0", "0.1.0-rc.1", 1)]
    [InlineData("0.1.0-rc.2", "0.1.0-rc.10", -1)] // numeric identifiers compare as numbers
    [InlineData("0.1.0-rc.1", "0.1.0-beta", 1)]
    [InlineData("0.1.0-alpha", "0.1.0-alpha.1", -1)]
    [InlineData("1.0.0", "0.99.99", 1)]
    [InlineData("v0.1.0+abc", "0.1.0", 0)]
    [InlineData("0.1.0-rc.0", "0.1.0-rc", 1)] // "0" alone is a valid numeric identifier
    public void ReleaseVersion_FollowsSemanticVersioning(string left, string right, int expected) =>
        Assert.Equal(expected, Math.Sign(ReleaseVersion.Compare(ReleaseVersion.Parse(left)!, ReleaseVersion.Parse(right)!)));

    [Theory]
    [InlineData("1.2")]
    [InlineData("1.2.3.4")]
    [InlineData("v1.2.x")]
    [InlineData("1.2.3-")]
    [InlineData("1.2.3-rc..1")]
    [InlineData("1.2.3-rc.1\nBcc: x")]
    [InlineData("v01.2.3")] // leading zeroes are not SemVer
    [InlineData("1.2.3-01")]
    [InlineData("1.2.3+bad\nvalue")] // invalid build metadata
    [InlineData("1.2.3+")]
    [InlineData(" 1.2.3")] // nothing around it
    [InlineData("1.2.3 ")]
    public void ReleaseVersion_RejectsWhatIsNoVersion(string value) => Assert.Null(ReleaseVersion.Parse(value));

    private static string Release(string tag) =>
        $$"""{"tag_name":"{{tag}}","html_url":"https://github.com/MK-ITS/MKITS-SupportSuite/releases/tag/{{tag}}","prerelease":false,"draft":false}""";

    private ServerUpdateCheck Create(string running, ServerUpdateOptions? options = null) => new(
        new FeedClientFactory(_feed), _database, _auditLog, new StaticOptionsMonitor<ServerUpdateOptions>(options ?? new ServerUpdateOptions()),
        _time, NullLogger<ServerUpdateCheck>.Instance, _outbox, running);

    private sealed class FeedHandler : HttpMessageHandler
    {
        private string _body = "{}";
        private HttpStatusCode _status = HttpStatusCode.OK;

        public int Requests { get; private set; }

        public DateTimeOffset? Date { get; set; }

        public TimeSpan? Age { get; set; }

        public void Answer(string body, HttpStatusCode status = HttpStatusCode.OK) => (_body, _status) = (body, status);

        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            Requests++;
            Assert.NotEmpty(request.Headers.UserAgent); // GitHub refuses requests without one
            var response = new HttpResponseMessage(_status) { Content = new StringContent(_body, Encoding.UTF8, "application/json") };
            response.Headers.Date = Date;
            response.Headers.Age = Age;
            return Task.FromResult(response);
        }
    }

    private sealed class FeedClientFactory(FeedHandler handler) : IHttpClientFactory
    {
        public HttpClient CreateClient(string name) => new(handler, disposeHandler: false);
    }
}
