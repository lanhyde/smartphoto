using System.Text.RegularExpressions;

namespace SmartPhoto.Core.Timeline;

/// <summary>
/// 放映配乐用的 Spotify 链接（docs/design/slideshow.md）：把用户粘贴的
/// 「https://open.spotify.com/playlist/37i9…?si=…」「https://open.spotify.com/intl-ja/album/…」「spotify:playlist:…」
/// 统一成 Spotify 桌面版认的 URI「spotify:playlist:37i9…」。只认歌单、专辑、单曲、艺人。
/// </summary>
public static partial class SpotifyLink
{
    public const string Prefix = "spotify:";

    [GeneratedRegex(@"^https?://open\.spotify\.com/(?:intl-[a-z]{2}(?:-[a-z]{2})?/)?(playlist|album|track|artist)/([A-Za-z0-9]{10,40})(?:[/?#].*)?$", RegexOptions.IgnoreCase)]
    private static partial Regex WebLink();

    [GeneratedRegex(@"^spotify:(playlist|album|track|artist):([A-Za-z0-9]{10,40})$", RegexOptions.IgnoreCase)]
    private static partial Regex UriLink();

    /// <summary>认得出来时返回「spotify:类型:id」，否则 null。</summary>
    public static string? Normalize(string? text)
    {
        var t = text?.Trim();
        if (string.IsNullOrEmpty(t)) return null;
        var m = WebLink().Match(t);
        if (!m.Success) m = UriLink().Match(t);
        return m.Success ? $"spotify:{m.Groups[1].Value.ToLowerInvariant()}:{m.Groups[2].Value}" : null;
    }

    /// <summary>设置里存的音乐是不是 Spotify 的（不是本机文件路径）。</summary>
    public static bool IsSpotify(string? music) => music?.StartsWith(Prefix, StringComparison.OrdinalIgnoreCase) == true;

    /// <summary>显示用：「Spotify 歌单」「Spotify 专辑」……</summary>
    public static string Describe(string uri) => uri.Split(':') is [_, var kind, _]
        ? "Spotify " + kind switch { "playlist" => L("歌单"), "album" => L("专辑"), "track" => L("单曲"), "artist" => L("艺人"), _ => kind }
        : "Spotify";
}
