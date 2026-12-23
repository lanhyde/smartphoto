using System.Net;
using System.Net.Http.Headers;
using System.Net.Sockets;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;

namespace SmartPhoto.Core.Music;

/// <summary>Spotify 的登录令牌。<see cref="ExpiresAtUtc"/> 之前 access token 可以用。</summary>
public sealed record SpotifyTokens(string AccessToken, string RefreshToken, DateTime ExpiresAtUtc);

/// <summary>歌单 / 专辑里的一首：URI（spotify:track:…）和歌名（和系统媒体控制里显示的标题比对，判断这首放完没有）。</summary>
public sealed record SpotifyTrack(string Uri, string Name);

/// <summary>系统媒体控制里 Spotify 报的歌名和 Web API 的歌名是不是同一首（大小写、「- Remastered」、括号里的 feat. 可能不同）。</summary>
public static class SpotifyTrackMatch
{
    public static bool SameTitle(string? playing, string? expected)
    {
        if (string.IsNullOrWhiteSpace(playing) || string.IsNullOrWhiteSpace(expected)) return false;
        var a = Core(playing);
        var b = Core(expected);
        return a.Length > 0 && b.Length > 0 && (a == b || a.StartsWith(b, StringComparison.Ordinal) || b.StartsWith(a, StringComparison.Ordinal));
    }

    /// <summary>去掉「 - 后缀」和括号里的东西，小写、去空白。</summary>
    private static string Core(string s)
    {
        int dash = s.IndexOf(" - ", StringComparison.Ordinal);
        if (dash > 0) s = s[..dash];
        var sb = new System.Text.StringBuilder();
        int depth = 0;
        foreach (var c in s)
        {
            if (c is '(' or '[' or '（') { depth++; continue; }
            if (c is ')' or ']' or '）') { if (depth > 0) depth--; continue; }
            if (depth == 0 && !char.IsWhiteSpace(c)) sb.Append(char.ToLowerInvariant(c));
        }
        return sb.ToString();
    }
}

/// <summary>令牌存在哪里（应用里用 Windows 凭据管理器）。</summary>
public interface ISpotifyTokenStore
{
    string? LoadRefreshToken();
    void SaveRefreshToken(string? refreshToken);
}

/// <summary>
/// 放映配乐用的 Spotify Web API（docs/design/slideshow.md 第三轮）：Authorization Code with PKCE 登录（没有 client secret），
/// 只读歌单 / 专辑里有哪些歌。2026-02 起开发模式的应用：应用的主人要有 Premium；歌单只能读自己建的或参与协作的。
/// </summary>
public sealed class SpotifyApi(HttpClient http, string clientId, ISpotifyTokenStore store)
{
    public const int RedirectPort = 43821;
    public const string RedirectUri = "http://127.0.0.1:43821/callback";
    public const string Scopes = "playlist-read-private playlist-read-collaborative";

    private const string AuthorizeUrl = "https://accounts.spotify.com/authorize";
    private const string TokenUrl = "https://accounts.spotify.com/api/token";
    private const string ApiBase = "https://api.spotify.com/v1/";

    private SpotifyTokens? _tokens;

    public string ClientId { get; } = clientId;

    public bool IsSignedIn => store.LoadRefreshToken() is { Length: > 0 };

    // ---------------- 登录 ----------------

    /// <summary>
    /// 登录：在 127.0.0.1:43821 上等浏览器回来，<paramref name="openBrowser"/> 打开 Spotify 的登录页；
    /// 拿到授权码后换成令牌，refresh token 存起来。用户关了浏览器没登录时等到 <paramref name="ct"/> 取消。
    /// </summary>
    public async Task SignInAsync(Action<Uri> openBrowser, CancellationToken ct)
    {
        var verifier = SpotifyPkce.NewVerifier();
        var state = SpotifyPkce.NewVerifier()[..16];
        using var listener = new TcpListener(IPAddress.Loopback, RedirectPort);
        listener.Start();
        openBrowser(SpotifyPkce.AuthorizeUri(ClientId, RedirectUri, SpotifyPkce.Challenge(verifier), state, Scopes));
        var query = await LoopbackCallback.WaitAsync(listener, ct).ConfigureAwait(false);

        if (query.TryGetValue("error", out var error)) throw new SpotifyException(L($"Spotify 未授权登录（{error}）"));
        if (!query.TryGetValue("state", out var gotState) || gotState != state) throw new SpotifyException(L("登录返回的信息不匹配，请重试"));
        if (!query.TryGetValue("code", out var code)) throw new SpotifyException(L("登录返回时缺少授权码"));

        var tokens = await PostTokenAsync(new()
        {
            ["grant_type"] = "authorization_code",
            ["code"] = code,
            ["redirect_uri"] = RedirectUri,
            ["client_id"] = ClientId,
            ["code_verifier"] = verifier,
        }, previousRefresh: null, ct).ConfigureAwait(false);
        _tokens = tokens;
        store.SaveRefreshToken(tokens.RefreshToken);
    }

    public void SignOut()
    {
        _tokens = null;
        store.SaveRefreshToken(null);
    }

    /// <summary>显示用：登录的是谁（读不到时 null）。</summary>
    public async Task<string?> GetDisplayNameAsync(CancellationToken ct)
    {
        using var doc = await GetJsonAsync("me", ct).ConfigureAwait(false);
        return doc.RootElement.TryGetProperty("display_name", out var n) ? n.GetString() : null;
    }

    // ---------------- 歌单 / 专辑里的歌 ----------------

    /// <summary>
    /// 「spotify:playlist:…」「spotify:album:…」里的歌（按顺序，跳过本地文件、播客、读不到的）；「spotify:track:…」就是它自己。
    /// 歌单不是自己建的或参与协作的：Spotify 只给名字不给歌，抛 <see cref="SpotifyException"/>。
    /// </summary>
    public async Task<IReadOnlyList<SpotifyTrack>> GetTracksAsync(string spotifyUri, CancellationToken ct)
    {
        var parts = spotifyUri.Split(':');
        if (parts.Length != 3) throw new SpotifyException(L("无法识别此 Spotify 链接"));
        var (kind, id) = (parts[1], parts[2]);
        var tracks = new List<SpotifyTrack>();
        switch (kind)
        {
            case "track":
            {
                using var doc = await GetJsonAsync($"tracks/{id}", ct).ConfigureAwait(false);
                if (SpotifyJson.Track(doc.RootElement) is { } t) tracks.Add(t);
                break;
            }
            case "album":
                await PageAsync($"albums/{id}/tracks?limit=50", SpotifyJson.AlbumPage, tracks, ct).ConfigureAwait(false);
                break;
            case "playlist":
            {
                using (var meta = await GetJsonAsync($"playlists/{id}", ct).ConfigureAwait(false))
                    if (!SpotifyJson.PlaylistHasItems(meta.RootElement))
                        throw new SpotifyException(L("此歌单并非您创建或参与协作的歌单，Spotify 不允许读取其中的歌曲。请使用您自己的歌单、专辑或单曲链接。"));
                await PageAsync($"playlists/{id}/items?limit=50", SpotifyJson.PlaylistPage, tracks, ct).ConfigureAwait(false);
                break;
            }
            default:
                throw new SpotifyException(L("仅支持歌单、专辑和单曲链接"));
        }
        if (tracks.Count == 0) throw new SpotifyException(L("其中没有可播放的歌曲"));
        return tracks;
    }

    private async Task PageAsync(string first, Func<JsonElement, (IReadOnlyList<SpotifyTrack> Tracks, string? Next)> parse,
        List<SpotifyTrack> into, CancellationToken ct)
    {
        string? url = first;
        for (int page = 0; url is not null && page < 40; page++)   // 最多 2,000 首
        {
            using var doc = await GetJsonAsync(url, ct).ConfigureAwait(false);
            var (tracks, next) = parse(doc.RootElement);
            into.AddRange(tracks);
            url = next;
        }
    }

    // ---------------- HTTP ----------------

    private async Task<JsonDocument> GetJsonAsync(string pathOrUrl, CancellationToken ct)
    {
        var url = pathOrUrl.StartsWith("https://", StringComparison.Ordinal) ? pathOrUrl : ApiBase + pathOrUrl;
        for (int attempt = 0; ; attempt++)
        {
            var token = await AccessTokenAsync(ct).ConfigureAwait(false);
            using var req = new HttpRequestMessage(HttpMethod.Get, url);
            req.Headers.Authorization = new AuthenticationHeaderValue("Bearer", token);
            using var res = await http.SendAsync(req, ct).ConfigureAwait(false);
            if (res.StatusCode == HttpStatusCode.Unauthorized && attempt == 0) { _tokens = null; continue; }   // 令牌过期了：刷新一次再试
            var body = await res.Content.ReadAsStringAsync(ct).ConfigureAwait(false);
            if (!res.IsSuccessStatusCode)
                throw new SpotifyException(res.StatusCode switch
                {
                    HttpStatusCode.Forbidden => L("Spotify 拒绝了请求（开发模式的应用要求应用所有者拥有 Premium，且登录的账号须已添加到应用的用户列表中）"),
                    HttpStatusCode.NotFound => L("在 Spotify 上未找到此链接"),
                    _ => L($"Spotify 返回 {(int)res.StatusCode}"),
                });
            return JsonDocument.Parse(body);
        }
    }

    private async Task<string> AccessTokenAsync(CancellationToken ct)
    {
        if (_tokens is { } t && t.ExpiresAtUtc > DateTime.UtcNow.AddMinutes(1)) return t.AccessToken;
        var refresh = store.LoadRefreshToken() ?? throw new SpotifyException(L("尚未登录 Spotify"));
        _tokens = await PostTokenAsync(new()
        {
            ["grant_type"] = "refresh_token",
            ["refresh_token"] = refresh,
            ["client_id"] = ClientId,
        }, refresh, ct).ConfigureAwait(false);
        if (_tokens.RefreshToken != refresh) store.SaveRefreshToken(_tokens.RefreshToken);   // Spotify 可能换一个新的
        return _tokens.AccessToken;
    }

    private async Task<SpotifyTokens> PostTokenAsync(Dictionary<string, string> form, string? previousRefresh, CancellationToken ct)
    {
        using var res = await http.PostAsync(TokenUrl, new FormUrlEncodedContent(form), ct).ConfigureAwait(false);
        var body = await res.Content.ReadAsStringAsync(ct).ConfigureAwait(false);
        if (!res.IsSuccessStatusCode)
        {
            if (previousRefresh is not null) store.SaveRefreshToken(null);   // 刷新不了（撤销了授权）：要重新登录
            throw new SpotifyException(body.Contains("invalid_client") ? L("Client ID 不正确，请检查") : L("Spotify 登录已失效，请重新登录"));
        }
        return SpotifyJson.Tokens(body, previousRefresh, DateTime.UtcNow);
    }
}

public sealed class SpotifyException(string message) : Exception(message);

/// <summary>PKCE（RFC 7636）和授权链接。</summary>
public static class SpotifyPkce
{
    public static string NewVerifier()
    {
        Span<byte> b = stackalloc byte[48];
        RandomNumberGenerator.Fill(b);
        return Base64Url(b);
    }

    public static string Challenge(string verifier) => Base64Url(SHA256.HashData(Encoding.ASCII.GetBytes(verifier)));

    public static Uri AuthorizeUri(string clientId, string redirectUri, string challenge, string state, string scopes) =>
        new("https://accounts.spotify.com/authorize?" + string.Join("&", new[]
        {
            ("client_id", clientId), ("response_type", "code"), ("redirect_uri", redirectUri),
            ("code_challenge_method", "S256"), ("code_challenge", challenge), ("state", state), ("scope", scopes),
        }.Select(p => $"{p.Item1}={Uri.EscapeDataString(p.Item2)}")));

    private static string Base64Url(ReadOnlySpan<byte> b) => Convert.ToBase64String(b).TrimEnd('=').Replace('+', '-').Replace('/', '_');
}

/// <summary>Spotify 返回的 JSON（单独拿出来方便测试）。</summary>
public static class SpotifyJson
{
    public static SpotifyTokens Tokens(string json, string? previousRefresh, DateTime nowUtc)
    {
        using var doc = JsonDocument.Parse(json);
        var r = doc.RootElement;
        var access = r.GetProperty("access_token").GetString() ?? throw new SpotifyException(L("Spotify 未返回令牌"));
        var refresh = r.TryGetProperty("refresh_token", out var rt) && rt.GetString() is { Length: > 0 } s ? s
            : previousRefresh ?? throw new SpotifyException(L("Spotify 未返回 refresh token"));
        int seconds = r.TryGetProperty("expires_in", out var e) && e.TryGetInt32(out var n) ? n : 3600;
        return new SpotifyTokens(access, refresh, nowUtc.AddSeconds(seconds));
    }

    /// <summary>一首歌（type = track、有 uri；本地文件 spotify:local: 放不了，跳过）。</summary>
    public static SpotifyTrack? Track(JsonElement t)
    {
        if (t.ValueKind != JsonValueKind.Object) return null;
        if (t.TryGetProperty("type", out var type) && type.GetString() != "track") return null;
        if (t.TryGetProperty("is_local", out var local) && local.ValueKind == JsonValueKind.True) return null;
        var uri = t.TryGetProperty("uri", out var u) ? u.GetString() : null;
        if (uri is null || !uri.StartsWith("spotify:track:", StringComparison.Ordinal)) return null;
        var name = t.TryGetProperty("name", out var nm) ? nm.GetString() ?? "" : "";
        return new SpotifyTrack(uri, name);
    }

    public static (IReadOnlyList<SpotifyTrack>, string?) AlbumPage(JsonElement page) =>
        (page.GetProperty("items").EnumerateArray().Select(Track).OfType<SpotifyTrack>().ToList(), Next(page));

    /// <summary>歌单的一页：2026-02 起每一项是 { "item": {…} }（以前叫 "track"），两种都认。</summary>
    public static (IReadOnlyList<SpotifyTrack>, string?) PlaylistPage(JsonElement page)
    {
        var list = new List<SpotifyTrack>();
        foreach (var entry in page.GetProperty("items").EnumerateArray())
        {
            var t = entry.TryGetProperty("item", out var item) ? item : entry.TryGetProperty("track", out var track) ? track : default;
            if (Track(t) is { } x) list.Add(x);
        }
        return (list, Next(page));
    }

    /// <summary>歌单的基本信息里有没有「items」（不是自己的歌单只给名字，没有这一项）。</summary>
    public static bool PlaylistHasItems(JsonElement playlist) =>
        playlist.TryGetProperty("items", out var i) && i.ValueKind == JsonValueKind.Object
        || playlist.TryGetProperty("tracks", out var t) && t.ValueKind == JsonValueKind.Object;

    private static string? Next(JsonElement page) => page.TryGetProperty("next", out var n) && n.ValueKind == JsonValueKind.String ? n.GetString() : null;
}

/// <summary>
/// 登录回来的那一下：浏览器打开 http://127.0.0.1:43821/callback?code=…。用 TcpListener 自己读请求行，
/// 不用 HttpListener（127.0.0.1 的前缀要管理员权限注册）。回一页「可以关掉这个页面了」。
/// </summary>
public static class LoopbackCallback
{
    public static async Task<Dictionary<string, string>> WaitAsync(TcpListener listener, CancellationToken ct)
    {
        while (true)
        {
            using var client = await listener.AcceptTcpClientAsync(ct).ConfigureAwait(false);
            using var stream = client.GetStream();
            var reader = new StreamReader(stream, Encoding.ASCII, leaveOpen: true);
            var requestLine = await reader.ReadLineAsync(ct).ConfigureAwait(false) ?? "";
            var query = ParseRequestLine(requestLine);
            bool done = query is not null;
            var html = done
                ? L("<html><head><meta charset=\"utf-8\"><title>SmartPhoto</title></head><body style=\"font-family:sans-serif;padding:40px\">已连接 Spotify。您可以关闭此页面并返回 SmartPhoto。</body></html>")
                : "<html><body>Not found</body></html>";
            var body = Encoding.UTF8.GetBytes(html);
            var head = Encoding.ASCII.GetBytes($"HTTP/1.1 {(done ? "200 OK" : "404 Not Found")}\r\nContent-Type: text/html; charset=utf-8\r\nContent-Length: {body.Length}\r\nConnection: close\r\n\r\n");
            await stream.WriteAsync(head, ct).ConfigureAwait(false);
            await stream.WriteAsync(body, ct).ConfigureAwait(false);
            if (query is not null) return query;   // 别的请求（favicon 之类）：继续等
        }
    }

    /// <summary>「GET /callback?code=…&amp;state=… HTTP/1.1」→ 参数；不是 /callback 时 null。</summary>
    public static Dictionary<string, string>? ParseRequestLine(string line)
    {
        var parts = line.Split(' ');
        if (parts.Length < 2 || parts[0] != "GET") return null;
        var target = parts[1];
        var q = target.IndexOf('?');
        var path = q < 0 ? target : target[..q];
        if (!path.Equals("/callback", StringComparison.OrdinalIgnoreCase)) return null;
        var result = new Dictionary<string, string>(StringComparer.Ordinal);
        if (q >= 0)
            foreach (var pair in target[(q + 1)..].Split('&', StringSplitOptions.RemoveEmptyEntries))
            {
                var eq = pair.IndexOf('=');
                var key = Uri.UnescapeDataString(eq < 0 ? pair : pair[..eq]);
                var value = eq < 0 ? "" : Uri.UnescapeDataString(pair[(eq + 1)..].Replace('+', ' '));
                result[key] = value;
            }
        return result;
    }
}
