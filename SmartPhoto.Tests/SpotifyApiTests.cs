using System.Net;
using System.Net.Sockets;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using SmartPhoto.Core.Music;

namespace SmartPhoto.Tests;

/// <summary>放映配乐的 Spotify 登录和读歌单（docs/design/slideshow.md 第三轮）。不连真的 Spotify。</summary>
public sealed class SpotifyApiTests
{
    private sealed class MemoryStore : ISpotifyTokenStore
    {
        public string? Refresh;
        public string? LoadRefreshToken() => Refresh;
        public void SaveRefreshToken(string? refreshToken) => Refresh = refreshToken;
    }

    /// <summary>假的 Spotify：按 URL 回固定的 JSON，记下收到的请求。</summary>
    private sealed class FakeSpotify : HttpMessageHandler
    {
        public readonly List<(string Url, string? Auth, string? Body)> Requests = [];
        public readonly Dictionary<string, (HttpStatusCode Status, string Json)> Routes = new();

        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct)
        {
            var url = request.RequestUri!.ToString();
            var body = request.Content is null ? null : await request.Content.ReadAsStringAsync(ct);
            Requests.Add((url, request.Headers.Authorization?.Parameter, body));
            var key = Routes.Keys.FirstOrDefault(k => url.StartsWith(k, StringComparison.Ordinal));
            var (status, json) = key is null ? (HttpStatusCode.NotFound, "{}") : Routes[key];
            return new HttpResponseMessage(status) { Content = new StringContent(json, Encoding.UTF8, "application/json") };
        }
    }

    private static string TrackJson(string id, string name, string type = "track", bool local = false) =>
        $$"""{"type":"{{type}}","uri":"spotify:{{(local ? "local" : type)}}:{{id}}","name":"{{name}}","is_local":{{(local ? "true" : "false")}}}""";

    [Fact]
    public void Pkce_ChallengeIsS256OfVerifier()
    {
        var v = SpotifyPkce.NewVerifier();
        Assert.InRange(v.Length, 43, 128);
        Assert.Matches("^[A-Za-z0-9_-]+$", v);
        var expected = Convert.ToBase64String(SHA256.HashData(Encoding.ASCII.GetBytes(v))).TrimEnd('=').Replace('+', '-').Replace('/', '_');
        Assert.Equal(expected, SpotifyPkce.Challenge(v));
        Assert.NotEqual(v, SpotifyPkce.NewVerifier());

        // RFC 7636 附录 B 的例子
        Assert.Equal("E9Melhoa2OwvFrEMTJguCHaoeK1t8URWbuGJSstw-cM", SpotifyPkce.Challenge("dBjftJeZ4CVP-mB92K27uhbUJU1p1r_wW1gFWFOEjXk"));
    }

    [Fact]
    public void AuthorizeUri_HasEverything()
    {
        var u = SpotifyPkce.AuthorizeUri("cid", SpotifyApi.RedirectUri, "chal", "st8", SpotifyApi.Scopes).AbsoluteUri;
        Assert.StartsWith("https://accounts.spotify.com/authorize?", u);
        foreach (var part in new[] { "client_id=cid", "response_type=code", "redirect_uri=http%3A%2F%2F127.0.0.1%3A43821%2Fcallback",
                                     "code_challenge_method=S256", "code_challenge=chal", "state=st8", "scope=playlist-read-private%20playlist-read-collaborative" })
            Assert.Contains(part, u);
    }

    [Fact]
    public void Json_PlaylistPage_BothFormats_SkipsLocalAndEpisodes()
    {
        var json = $$"""
            {"items":[
              {"item":{{TrackJson("A111111111", "One")}}},
              {"track":{{TrackJson("B222222222", "Two")}}},
              {"item":{{TrackJson("C333333333", "Podcast", type: "episode")}}},
              {"item":{{TrackJson("D444444444", "Mine.mp3", local: true)}}},
              {"item":null}
            ],"next":"https://api.spotify.com/v1/playlists/x/items?offset=50"}
            """;
        using var doc = JsonDocument.Parse(json);
        var (tracks, next) = SpotifyJson.PlaylistPage(doc.RootElement);
        Assert.Equal(["spotify:track:A111111111", "spotify:track:B222222222"], tracks.Select(t => t.Uri));
        Assert.Equal("One", tracks[0].Name);
        Assert.EndsWith("offset=50", next);
    }

    [Fact]
    public void Json_Tokens_KeepsOldRefreshWhenNotRotated()
    {
        var now = new DateTime(2026, 11, 30, 0, 0, 0, DateTimeKind.Utc);
        var t = SpotifyJson.Tokens("""{"access_token":"AT","expires_in":3600}""", "OLD", now);
        Assert.Equal(("AT", "OLD", now.AddHours(1)), (t.AccessToken, t.RefreshToken, t.ExpiresAtUtc));
        Assert.Equal("NEW", SpotifyJson.Tokens("""{"access_token":"AT","refresh_token":"NEW"}""", "OLD", now).RefreshToken);
    }

    [Fact]
    public void Json_PlaylistHasItems_OnlyForOwnPlaylists()
    {
        using var own = JsonDocument.Parse("""{"name":"Mine","items":{"total":3}}""");
        using var other = JsonDocument.Parse("""{"name":"Today's Top Hits"}""");
        Assert.True(SpotifyJson.PlaylistHasItems(own.RootElement));
        Assert.False(SpotifyJson.PlaylistHasItems(other.RootElement));
    }

    [Theory]
    [InlineData("GET /callback?code=abc%2Fd&state=xyz HTTP/1.1", "abc/d", "xyz")]
    [InlineData("GET /CALLBACK?state=s1&code=c1 HTTP/1.1", "c1", "s1")]
    public void Callback_ParsesQuery(string line, string code, string state)
    {
        var q = LoopbackCallback.ParseRequestLine(line)!;
        Assert.Equal(code, q["code"]);
        Assert.Equal(state, q["state"]);
    }

    [Theory]
    [InlineData("GET /favicon.ico HTTP/1.1")]
    [InlineData("POST /callback?code=1 HTTP/1.1")]
    [InlineData("")]
    public void Callback_IgnoresOtherRequests(string line) => Assert.Null(LoopbackCallback.ParseRequestLine(line));

    [Fact]
    public async Task Callback_RealSocket_IgnoresFaviconThenReturnsQuery()
    {
        using var listener = new TcpListener(IPAddress.Loopback, 0);
        listener.Start();
        int port = ((IPEndPoint)listener.LocalEndpoint).Port;
        var wait = LoopbackCallback.WaitAsync(listener, new CancellationTokenSource(TimeSpan.FromSeconds(10)).Token);
        using var browser = new HttpClient();
        var favicon = await browser.GetAsync($"http://127.0.0.1:{port}/favicon.ico");
        Assert.Equal(HttpStatusCode.NotFound, favicon.StatusCode);
        var page = await browser.GetStringAsync($"http://127.0.0.1:{port}/callback?code=C0DE&state=S7");
        Assert.Contains("可以关闭此页面", page);
        var q = await wait;
        Assert.Equal("C0DE", q["code"]);
    }

    [Fact]
    public async Task SignIn_ExchangesCode_StoresRefresh_ThenReadsOwnPlaylistAcrossPages()
    {
        var fake = new FakeSpotify();
        fake.Routes["https://accounts.spotify.com/api/token"] = (HttpStatusCode.OK, """{"access_token":"AT1","refresh_token":"RT1","expires_in":3600}""");
        fake.Routes["https://api.spotify.com/v1/playlists/PL1/items?limit=50"] = (HttpStatusCode.OK,
            $$"""{"items":[{"item":{{TrackJson("A111111111", "One")}}}],"next":"https://api.spotify.com/v1/playlists/PL1/items?offset=1"}""");
        fake.Routes["https://api.spotify.com/v1/playlists/PL1/items?offset=1"] = (HttpStatusCode.OK,
            $$"""{"items":[{"item":{{TrackJson("B222222222", "Two")}}}],"next":null}""");
        fake.Routes["https://api.spotify.com/v1/playlists/PL1"] = (HttpStatusCode.OK, """{"name":"Mine","items":{"total":2}}""");
        var store = new MemoryStore();
        var api = new SpotifyApi(new HttpClient(fake), "CID", store);

        // 「浏览器」：拿到授权链接后，带着同样的 state 访问回调地址
        await api.SignInAsync(authorize =>
        {
            var state = System.Web.HttpUtility.ParseQueryString(authorize.Query)["state"];
            _ = Task.Run(async () =>
            {
                await Task.Delay(100);
                using var browser = new HttpClient();
                await browser.GetStringAsync($"{SpotifyApi.RedirectUri}?code=AUTHCODE&state={state}");
            });
        }, new CancellationTokenSource(TimeSpan.FromSeconds(10)).Token);

        Assert.Equal("RT1", store.Refresh);
        var tokenBody = fake.Requests.Single(r => r.Url.EndsWith("/api/token")).Body!;
        Assert.Contains("grant_type=authorization_code", tokenBody);
        Assert.Contains("code=AUTHCODE", tokenBody);
        Assert.Contains("code_verifier=", tokenBody);
        Assert.DoesNotContain("client_secret", tokenBody);

        var tracks = await api.GetTracksAsync("spotify:playlist:PL1", CancellationToken.None);
        Assert.Equal(["One", "Two"], tracks.Select(t => t.Name));
        Assert.All(fake.Requests.Where(r => r.Url.StartsWith("https://api.spotify.com")), r => Assert.Equal("AT1", r.Auth));
    }

    [Fact]
    public async Task NotOwnedPlaylist_ExplainsWhy()
    {
        var fake = new FakeSpotify();
        fake.Routes["https://accounts.spotify.com/api/token"] = (HttpStatusCode.OK, """{"access_token":"AT","expires_in":3600}""");
        fake.Routes["https://api.spotify.com/v1/playlists/TOP"] = (HttpStatusCode.OK, """{"name":"Today's Top Hits"}""");
        var api = new SpotifyApi(new HttpClient(fake), "CID", new MemoryStore { Refresh = "RT" });
        var ex = await Assert.ThrowsAsync<SpotifyException>(() => api.GetTracksAsync("spotify:playlist:TOP", CancellationToken.None));
        Assert.Contains("并非您创建", ex.Message);
    }

    [Theory]
    [InlineData("Cut To The Feeling", "Cut To The Feeling", true)]
    [InlineData("cut to the feeling", "Cut To The Feeling", true)]
    [InlineData("Bohemian Rhapsody - Remastered 2011", "Bohemian Rhapsody - Remastered 2011", true)]
    [InlineData("Bohemian Rhapsody", "Bohemian Rhapsody - Remastered 2011", true)]
    [InlineData("Stay (with Justin Bieber)", "Stay", true)]
    [InlineData("Run Away With Me", "Cut To The Feeling", false)]
    [InlineData("", "Cut To The Feeling", false)]
    [InlineData("Anything", "", false)]
    public void TrackMatch(string playing, string expected, bool same) => Assert.Equal(same, SpotifyTrackMatch.SameTitle(playing, expected));

    [Fact]
    public async Task RevokedRefreshToken_SignsOut()
    {
        var fake = new FakeSpotify();
        fake.Routes["https://accounts.spotify.com/api/token"] = (HttpStatusCode.BadRequest, """{"error":"invalid_grant"}""");
        var store = new MemoryStore { Refresh = "RT" };
        var api = new SpotifyApi(new HttpClient(fake), "CID", store);
        await Assert.ThrowsAsync<SpotifyException>(() => api.GetTracksAsync("spotify:album:AL1", CancellationToken.None));
        Assert.Null(store.Refresh);
        Assert.False(api.IsSignedIn);
    }
}
