using System;
using System.Collections.Generic;
using System.Linq;
using System.Net.Http;
using System.Threading;
using System.Threading.Tasks;
using SmartPhoto.Core.Music;
using SmartPhoto.ViewModels;
using Windows.Media.Control;
using Windows.Security.Credentials;
using Windows.System;

namespace SmartPhoto.Platform;

/// <summary>
/// 放映配乐用 Spotify（docs/design/slideshow.md 第三轮）。
/// 桌面版打开「spotify:playlist:…」只会显示歌单、不会播；打开「spotify:track:…」会直接播这首。
/// 所以登录后用 Web API 读出歌单 / 专辑里的歌，一首一首用 track 链接打开；
/// 通过系统媒体控制（GlobalSystemMediaTransportControls）看 Spotify 正在放什么：换了歌或者放完了就打开下一首，放完一轮从头来。
/// 单曲链接不用登录。暂停 / 继续 / 退出也走系统媒体控制。
/// </summary>
internal sealed class SpotifyMusic
{
    private static readonly HttpClient s_http = new() { Timeout = TimeSpan.FromSeconds(20) };
    private static SpotifyApi? s_api;

    private GlobalSystemMediaTransportControlsSession? _session;
    private CancellationTokenSource? _cts;
    private IReadOnlyList<SpotifyTrack> _tracks = [];
    private int _index;
    private bool _paused, _playing;

    /// <summary>装了 Spotify 桌面版（「spotify:」协议有程序接）。</summary>
    public static async Task<bool> IsInstalledAsync()
    {
        try { return await Launcher.QueryUriSupportAsync(new Uri("spotify:"), LaunchQuerySupportType.Uri) == LaunchQuerySupportStatus.Available; }
        catch (Exception) { return false; }
    }

    /// <summary>按设置里的 Client ID 得到接口；没填 null。换了 Client ID 就是新的。</summary>
    public static SpotifyApi? Api
    {
        get
        {
            if (AppSettings.SpotifyClientId is not { } id) return null;
            if (s_api?.ClientId != id) s_api = new SpotifyApi(s_http, id, new VaultTokenStore());
            return s_api;
        }
    }

    /// <summary>
    /// 开始放这个链接。<paramref name="bringBack"/>：每次打开 Spotify 后把放映窗口拿回前面；
    /// <paramref name="notify"/>：放不了的原因（没登录、不是自己的歌单……），放映顶上显示一下。
    /// </summary>
    public async Task StartAsync(string spotifyUri, Action bringBack, Action<string> notify)
    {
        _cts = new CancellationTokenSource();
        var ct = _cts.Token;
        if (spotifyUri.StartsWith("spotify:track:", StringComparison.Ordinal))
            _tracks = [new SpotifyTrack(spotifyUri, "")];   // 单曲不用登录；名字不知道，看它放完
        else if (Api is not { IsSignedIn: true } api)
        {
            notify(L("如需按顺序播放 Spotify 歌单 / 专辑，请先在音乐菜单的「使用 Spotify 歌单…」中登录。"));
            return;
        }
        else
        {
            try { _tracks = await api.GetTracksAsync(spotifyUri, ct); }
            catch (SpotifyException ex) { notify(ex.Message); return; }
            catch (HttpRequestException) { notify(L("无法连接 Spotify，本次播放无音乐。")); return; }
            catch (OperationCanceledException) { return; }
            if (_tracks.Count == 0) { notify(L("其中没有可在 Spotify 中播放的歌曲。")); return; }
        }
        if (ct.IsCancellationRequested) return;
        _index = 0;
        _ = FollowAsync(bringBack, ct);
    }

    /// <summary>打开一首，然后每秒看一次 Spotify 在放什么：这首放完或者换成别的歌了，就开下一首。</summary>
    private async Task FollowAsync(Action bringBack, CancellationToken ct)
    {
        try
        {
            while (!ct.IsCancellationRequested)
            {
                var track = _tracks[_index];
                if (!await Launcher.LaunchUriAsync(new Uri(track.Uri))) return;
                _playing = true;
                bringBack();
                var launched = DateTime.UtcNow;
                string? actualTitle = null;   // Spotify 报的这首的名字（和 Web API 的可能写法不同）
                bool advance = false;
                while (!advance)
                {
                    await Task.Delay(1000, ct);
                    if (_paused) continue;
                    var elapsed = DateTime.UtcNow - launched;
                    if (elapsed < TimeSpan.FromSeconds(3)) continue;   // Spotify 还在换歌
                    if (elapsed < TimeSpan.FromSeconds(10)) bringBack();   // Spotify 刚启动时会晚一点跳到前面
                    _session ??= await FindSessionAsync();
                    if (_session is not { } s) continue;
                    GlobalSystemMediaTransportControlsSessionMediaProperties props;
                    try { props = await s.TryGetMediaPropertiesAsync(); }
                    catch (Exception) { _session = null; continue; }
                    var title = props.Title ?? "";
                    if (actualTitle is null)
                    {
                        if (SpotifyTrackMatch.SameTitle(title, track.Name) || elapsed > TimeSpan.FromSeconds(15)) actualTitle = title;
                        continue;
                    }
                    if (title != actualTitle) advance = true;   // 放到下一首（Spotify 自己的自动播放）或者用户换了歌
                    else if (AtEnd(s)) advance = true;           // 放完停住了
                }
                _index = (_index + 1) % _tracks.Count;
            }
        }
        catch (OperationCanceledException) { }
        catch (Exception ex) { App.LogCrash("Spotify 按顺序播放", ex); }
    }

    private static bool AtEnd(GlobalSystemMediaTransportControlsSession s)
    {
        try
        {
            if (s.GetPlaybackInfo().PlaybackStatus == GlobalSystemMediaTransportControlsSessionPlaybackStatus.Playing) return false;
            var t = s.GetTimelineProperties();
            return t.EndTime > TimeSpan.Zero && t.Position >= t.EndTime - TimeSpan.FromSeconds(2);
        }
        catch (Exception) { return false; }
    }

    public async Task PauseAsync()
    {
        _paused = true;
        try { if (_playing && (_session ??= await FindSessionAsync()) is { } s) await s.TryPauseAsync(); }
        catch (Exception) { }
    }

    public async Task ResumeAsync()
    {
        _paused = false;
        try { if (_playing && (_session ??= await FindSessionAsync()) is { } s) await s.TryPlayAsync(); }
        catch (Exception) { }
    }

    /// <summary>放映结束：是我们在放就暂停。</summary>
    public async Task StopAsync()
    {
        _cts?.Cancel();
        if (_playing && !_paused) await PauseAsync();
        _session = null;
        _playing = false;
    }

    private static async Task<GlobalSystemMediaTransportControlsSession?> FindSessionAsync()
    {
        try
        {
            var manager = await GlobalSystemMediaTransportControlsSessionManager.RequestAsync();
            return manager.GetSessions().FirstOrDefault(s => s.SourceAppUserModelId.Contains("Spotify", StringComparison.OrdinalIgnoreCase));
        }
        catch (Exception) { return null; }
    }

    /// <summary>refresh token 存在 Windows 凭据管理器里（按当前用户加密），不放设置文件。</summary>
    private sealed class VaultTokenStore : ISpotifyTokenStore
    {
        private const string Resource = "SmartPhoto.Spotify", User = "refresh_token";

        public string? LoadRefreshToken()
        {
            try
            {
                var c = new PasswordVault().Retrieve(Resource, User);
                c.RetrievePassword();
                return c.Password;
            }
            catch (Exception) { return null; }   // 没存过时 Retrieve 会抛
        }

        public void SaveRefreshToken(string? refreshToken)
        {
            var vault = new PasswordVault();
            try { vault.Remove(vault.Retrieve(Resource, User)); } catch (Exception) { }
            if (refreshToken is { Length: > 0 }) vault.Add(new PasswordCredential(Resource, User, refreshToken));
        }
    }
}
