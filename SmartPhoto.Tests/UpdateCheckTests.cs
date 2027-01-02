using System.Net;
using System.Text;
using SmartPhoto.Core.Updates;

namespace SmartPhoto.Tests;

/// <summary>检查新版本（docs/design/update-and-purpose.md 第 3 节）。</summary>
public class UpdateCheckTests
{
    private static readonly DateTime Now = new(2027, 2, 1, 12, 0, 0, DateTimeKind.Utc);
    private static readonly Version Current = new(1, 1, 0, 0);
    private static LatestRelease Release(string version, double hoursAgo = 48) => new(UpdateCheck.ParseVersion(version)!, Now.AddHours(-hoursAgo));
    private static UpdateState State(LatestRelease? latest = null) => new(true, null, latest, null, null);

    private sealed class Fake(Func<HttpRequestMessage, HttpResponseMessage> reply) : HttpMessageHandler
    {
        public List<HttpRequestMessage> Requests { get; } = [];
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct)
        {
            Requests.Add(request);
            return Task.FromResult(reply(request));
        }
    }

    private static async Task<LatestRelease?> Fetch(HttpStatusCode code, string body)
    {
        using var http = UpdateCheck.CreateClient(new Fake(_ => new(code) { Content = new StringContent(body, Encoding.UTF8, "application/json") }));
        return await UpdateCheck.FetchAsync(http);
    }

    [Theory]
    [InlineData("v1.2.3.0", "1.2.3")]
    [InlineData("v1.10.0", "1.10.0")]
    [InlineData("1.2.3", "1.2.3")]
    [InlineData("v1.2", null)]
    [InlineData("v1.2.3-beta", null)]
    [InlineData("v1.2.3\n", null)]
    [InlineData("v1.2.3.4.5", null)]
    [InlineData("v999999999999.0.0", null)]
    [InlineData("v１.２.３", null)]
    [InlineData("", null)]
    [InlineData(null, null)]
    public void ParseVersion(string? text, string? expected) => Assert.Equal(expected, UpdateCheck.ParseVersion(text)?.ToString());

    [Theory]
    [InlineData("1.10.0", "1.9.0", true)]
    [InlineData("1.1.1", "1.1.0.0", true)]
    [InlineData("1.1.0", "1.1.0.0", false)]
    [InlineData("1.1.0", "1.1.0.5", false)]   // MSI 只比前三段
    [InlineData("1.0.1", "1.1.0.0", false)]
    public void IsNewer(string latest, string current, bool newer) => Assert.Equal(newer, UpdateCheck.IsNewer(new(latest), new(current)));

    [Fact]
    public async Task Fetch_ReadsOnlyVersionAndTime()
    {
        var r = await Fetch(HttpStatusCode.OK, """{"html_url":"https://evil.example/","tag_name":"v1.2.0.0","name":"x","published_at":"2027-01-31T12:00:00Z","assets":[{"size":1}]}""");
        Assert.Equal(new LatestRelease(new(1, 2, 0), new(2027, 1, 31, 12, 0, 0, DateTimeKind.Utc)), r);
    }

    [Theory]
    [InlineData(HttpStatusCode.Forbidden, """{"message":"API rate limit exceeded"}""")]
    [InlineData(HttpStatusCode.NotFound, "{}")]
    [InlineData(HttpStatusCode.OK, "<html>请登录</html>")]   // 酒店、机场的登录页
    [InlineData(HttpStatusCode.OK, "")]
    [InlineData(HttpStatusCode.OK, "[]")]
    [InlineData(HttpStatusCode.OK, """{"tag_name":12,"published_at":"2027-01-31T12:00:00Z"}""")]
    [InlineData(HttpStatusCode.OK, """{"tag_name":"nightly","published_at":"2027-01-31T12:00:00Z"}""")]
    [InlineData(HttpStatusCode.OK, """{"tag_name":"v1.2.0","published_at":"yesterday"}""")]
    [InlineData(HttpStatusCode.OK, """{"tag_name":"v1.2.0","published_at":null}""")]
    public async Task Fetch_BadReply_IsNull(HttpStatusCode code, string body) => Assert.Null(await Fetch(code, body));

    [Fact]
    public async Task Fetch_TooBig_Offline_Timeout_AreNull()
    {
        Assert.Null(await Fetch(HttpStatusCode.OK, new string(' ', 2 << 20)));
        using var offline = UpdateCheck.CreateClient(new Fake(_ => throw new HttpRequestException("offline")));
        Assert.Null(await UpdateCheck.FetchAsync(offline));
        using var slow = UpdateCheck.CreateClient(new Fake(_ => throw new TaskCanceledException()));
        Assert.Null(await UpdateCheck.FetchAsync(slow));
    }

    /// <summary>请求里没有版本号，也没有别的能认出用户的东西。</summary>
    [Fact]
    public async Task Request_SendsOnlyTheName()
    {
        var fake = new Fake(_ => new(HttpStatusCode.NotFound));
        using var http = UpdateCheck.CreateClient(fake);
        await UpdateCheck.FetchAsync(http);
        var request = Assert.Single(fake.Requests);
        Assert.Equal(HttpMethod.Get, request.Method);
        Assert.Equal(UpdateCheck.Url, request.RequestUri!.ToString());
        Assert.Equal(["Accept", "User-Agent"], request.Headers.Select(h => h.Key).Order());
        Assert.Equal("SmartPhoto", request.Headers.UserAgent.ToString());
    }

    [Fact]
    public void IsDue()
    {
        Assert.True(UpdateCheck.IsDue(State(), null, Now));
        Assert.False(UpdateCheck.IsDue(State() with { Enabled = false }, null, Now));
        Assert.False(UpdateCheck.IsDue(State() with { LastCheckUtc = Now.AddHours(-23) }, null, Now));
        Assert.True(UpdateCheck.IsDue(State() with { LastCheckUtc = Now.AddHours(-24) }, null, Now));
        Assert.False(UpdateCheck.IsDue(State(), Now.AddHours(-5), Now));
        Assert.True(UpdateCheck.IsDue(State(), Now.AddHours(-6), Now));
        Assert.True(UpdateCheck.IsDue(State() with { LastCheckUtc = Now.AddDays(300) }, null, Now));   // 时间往回调过
    }

    [Fact]
    public void ToAnnounce()
    {
        var s = State(Release("1.2.0"));
        Assert.Equal(s.Latest, UpdateCheck.ToAnnounce(s, Current, Now));
        Assert.Null(UpdateCheck.ToAnnounce(s with { Enabled = false }, Current, Now));
        Assert.Null(UpdateCheck.ToAnnounce(State(), Current, Now));
        Assert.Null(UpdateCheck.ToAnnounce(s, new(1, 2, 0, 0), Now));   // 已经装了
        Assert.Null(UpdateCheck.ToAnnounce(State(Release("1.2.0", hoursAgo: 23)), Current, Now));
        Assert.NotNull(UpdateCheck.ToAnnounce(State(Release("1.2.0", hoursAgo: 24)), Current, Now));
        // 跳过的那一版不提示，更新的照样提示
        Assert.Null(UpdateCheck.ToAnnounce(s with { Skipped = new(1, 2, 0) }, Current, Now));
        Assert.NotNull(UpdateCheck.ToAnnounce(State(Release("1.2.1")) with { Skipped = new(1, 2, 0) }, Current, Now));
        // ×
        Assert.Null(UpdateCheck.ToAnnounce(s with { SnoozedUntilUtc = Now.AddDays(1) }, Current, Now));
        Assert.NotNull(UpdateCheck.ToAnnounce(s with { SnoozedUntilUtc = Now }, Current, Now));
        Assert.NotNull(UpdateCheck.ToAnnounce(s with { SnoozedUntilUtc = Now.AddDays(300) }, Current, Now));
    }
}
