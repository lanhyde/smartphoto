using System;
using System.IO;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.UI.Composition;
using Microsoft.UI.Dispatching;
using Microsoft.UI.Input;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Hosting;
using Microsoft.UI.Xaml.Input;
using Windows.Foundation;
using Windows.Media.Core;
using Windows.Media.Playback;
using Windows.Storage;
using SmartPhoto.Core.Editing;
using SmartPhoto.Imaging;

namespace SmartPhoto.Controls.Viewer;

/// <summary>
/// 实况照片：照片配了 MOV 的，顶栏显示「实况」标记。
///   · 鼠标悬停在标记上 / 点标记 / 按空格：播放一遍；
///   · 按住照片不动 0.3 秒：播放，松开停止（iOS 的长按）。
/// 视频层盖在照片上面，开始出画面才淡入，放完淡出回到照片。
/// MediaPlayer 只建一个，换照片时换源；只在真的要播放时才打开 MOV（机械硬盘上不白白读盘）。
/// <para>
/// 选了效果的（docs/design/live-effects.md 第 9 节）：标记换成「循环」「来回」「长曝光」。
/// 循环、来回打开 0.3 秒后静音循环播放做好的小视频（<see cref="LiveEffectCache"/>，第一次要做一两秒），空格 / 点标记暂停、继续，
/// 悬停、按住不再另外播放。长曝光就是一张图（照片本身已经是叠好的），不播放。
/// </para>
/// </summary>
public sealed partial class PhotoViewer
{
    private static readonly TimeSpan s_holdDelay = TimeSpan.FromMilliseconds(300);
    private const double HoldSlop = 8;   // 按住时允许的抖动（逻辑像素），超过算拖动

    private Func<long, string?>? _liveResolver;
    private MediaPlayer? _player;
    private Visual? _liveVisual;
    private long? _livePhotoId;          // _livePath 属于哪张照片（正在查的也算）；null = 没有（库外文件的 id 是负数）
    private string? _livePath;           // 当前照片的实况视频；null = 不是实况照片
    private string? _loadedLivePath;     // 播放器当前加载着的
    private bool _livePlaying;
    private int _livePlayToken;          // 每次开始/停止加一，丢弃过期的异步回调

    private LiveEffect _liveEffect;       // 这张选的效果（Live = 原样）
    private string? _effectClip;          // 循环、来回做好的小视频；null = 没有（还在做、做不出来、不是循环来回）
    private bool _effectPaused;
    private DateTime _liveShownAt;

    /// <summary>这张在循环播放效果（循环、来回）：悬停、按住不另外播放，空格暂停 / 继续。</summary>
    private bool IsEffectLoop => _effectClip is not null;

    private DispatcherQueueTimer? _holdTimer;
    private Point _pressPoint;
    private bool _holdPlaying;

    /// <param name="liveResolver">照片 id → 实况视频完整路径（不是实况为 null）。在后台线程调用。</param>
    public void Initialize(Core.Thumbnails.ThumbnailService thumbnails, Func<long, string?> liveResolver)
    {
        _thumbnails = thumbnails;
        _liveResolver = liveResolver;
    }

    /// <summary>换到另一张照片时调用：停掉上一张的视频，去查这张是不是实况。</summary>
    private void OnPhotoChangedForLive(long photoId)
    {
        if (photoId == _livePhotoId) return;   // 同一张（比如窗口改变大小重排），保持原样
        StopLive(immediate: true);
        CancelHold();
        _livePhotoId = photoId;
        _livePath = null;
        _liveEffect = LiveEffect.Live;
        _effectClip = null;
        _effectPaused = false;
        _liveShownAt = DateTime.UtcNow;
        LiveButton.Visibility = Visibility.Collapsed;
        _ = ResolveLiveAsync(photoId);
    }

    private async Task ResolveLiveAsync(long photoId)
    {
        if (_liveResolver is not { } resolve) return;
        string? path;
        EditRecipe? recipe;
        try
        {
            (path, recipe) = await Task.Run(() =>
            {
                var p = resolve(photoId);
                return (p is not null && File.Exists(p) ? p : null, GetRecipe(photoId));
            });
        }
        catch (Exception) { return; }

        if (photoId != _livePhotoId || !IsOpen) return;
        var effect = recipe?.LiveEffect ?? LiveEffect.Live;
        if (path is null)
        {
            // 长曝光的视频不见了：显示的是原照片，说一声（docs/design/live-effects.md 第 7 节）
            if (effect != LiveEffect.LongExposure) return;
            LiveText.Text = L("长曝光 · 未找到视频");
            ToolTipService.SetToolTip(LiveButton, L("未找到实况视频，无法显示长曝光，当前显示的是原照片。"));
            LiveButton.Visibility = Visibility.Visible;
            return;
        }
        _livePath = path;
        _liveEffect = effect;
        LiveText.Text = EffectLabel(effect);
        ToolTipService.SetToolTip(LiveButton, effect switch
        {
            LiveEffect.Loop or LiveEffect.Bounce => L($"{EffectLabel(effect)}：持续静音播放（空格键暂停 / 继续）"),
            LiveEffect.LongExposure => L("长曝光：将实况视频的所有帧叠加为一张照片"),
            _ => L("实况照片：悬停或按住照片播放 (空格)"),
        });
        LiveButton.Visibility = Visibility.Visible;
        if (effect is LiveEffect.Loop or LiveEffect.Bounce) await StartEffectAsync(photoId, path, recipe!);
    }

    private static string EffectLabel(LiveEffect e) => e switch
    {
        LiveEffect.Loop => L("循环"),
        LiveEffect.Bounce => L("来回"),
        LiveEffect.LongExposure => L("长曝光"),
        _ => L("实况"),
    };

    /// <summary>循环、来回：做好（或从缓存拿）小视频，打开 0.3 秒后开始循环播放。</summary>
    private async Task StartEffectAsync(long photoId, string videoPath, EditRecipe recipe)
    {
        string? clip;
        try { clip = await LiveEffectCache.ClipAsync(videoPath, recipe, CancellationToken.None); }
        catch (Exception) { clip = null; }
        if (photoId != _livePhotoId || !IsOpen) return;
        if (clip is null)
        {
            // 做不出来：当普通实况照片（悬停、按住播放原视频）
            LiveText.Text = L($"{EffectLabel(_liveEffect)} · 无法生成");
            ToolTipService.SetToolTip(LiveButton, L("此视频无法生成该效果（无法读取或时长过短）。悬停或按住照片可播放原视频"));
            _liveEffect = LiveEffect.Live;
            return;
        }
        _effectClip = clip;
        var wait = TimeSpan.FromMilliseconds(300) - (DateTime.UtcNow - _liveShownAt);
        if (wait > TimeSpan.Zero) await Task.Delay(wait);
        if (photoId != _livePhotoId || !IsOpen || _effectPaused || Editor.IsOpen) return;
        PlayLive();
    }

    /// <summary>循环、来回：暂停 / 继续（停在当前那一帧上）。</summary>
    private void ToggleEffectPause()
    {
        if (!IsEffectLoop) return;
        if (_livePlaying && !_effectPaused)
        {
            _effectPaused = true;
            _player?.Pause();
        }
        else
        {
            _effectPaused = false;
            if (_livePlaying && _player is not null) _player.Play();
            else PlayLive();
        }
    }

    private void EnsurePlayer()
    {
        if (_player is not null) return;
        _player = new MediaPlayer { AutoPlay = false, IsLoopingEnabled = false };
        _player.CommandManager.IsEnabled = false;   // 不接管系统媒体键 / 不出现在媒体浮窗里
        _player.MediaEnded += (_, _) => DispatcherQueue.TryEnqueue(() => StopLive(immediate: false, keepHold: _holdPlaying));
        _player.MediaFailed += (_, e) => DispatcherQueue.TryEnqueue(() => OnLiveFailed(e.Error, e.ErrorMessage));
        _player.PlaybackSession.PlaybackStateChanged += (s, _) =>
        {
            if (s.PlaybackState != MediaPlaybackState.Playing) return;
            DispatcherQueue.TryEnqueue(() => { if (_livePlaying) FadeLive(visible: true); });
        };
        LiveVideo.SetMediaPlayer(_player);
        _liveVisual = ElementCompositionPreview.GetElementVisual(LiveVideo);
        _liveVisual.Opacity = 0;
    }

    /// <summary>从头播放一遍当前照片的实况视频。</summary>
    private async void PlayLive()
    {
        if (_livePath is null || _closing || !IsOpen || _liveEffect == LiveEffect.LongExposure) return;
        // 循环、来回放做好的小视频（一直循环），否则放原视频一遍
        string path = _effectClip ?? _livePath;
        EnsurePlayer();
        int token = ++_livePlayToken;
        long? photoId = _livePhotoId;

        if (_loadedLivePath != path)
        {
            try
            {
                var file = await StorageFile.GetFileFromPathAsync(path);
                if (token != _livePlayToken || photoId != _livePhotoId) return;
                _player!.Source = MediaSource.CreateFromStorageFile(file);
                _loadedLivePath = path;
            }
            catch (Exception ex)
            {
                if (token == _livePlayToken) OnLiveFailed(null, ex.Message);
                return;
            }
        }

        _livePlaying = true;
        LiveVideo.Visibility = Visibility.Visible;
        _player!.IsLoopingEnabled = IsEffectLoop;
        _player.PlaybackSession.Position = TimeSpan.Zero;
        _player.Play();
    }

    /// <param name="immediate">true = 直接隐藏（换照片、关闭）；false = 淡出回到照片。</param>
    /// <param name="keepHold">视频放完了但手还按着：停在照片上，等松开时不用再做什么。</param>
    private void StopLive(bool immediate, bool keepHold = false)
    {
        if (!keepHold) _holdPlaying = false;
        if (_player is null) return;
        int token = ++_livePlayToken;
        bool wasPlaying = _livePlaying;
        _livePlaying = false;

        if (immediate || !Motion.Enabled || !wasPlaying)
        {
            _player.Pause();
            if (_liveVisual is not null) { _liveVisual.StopAnimation("Opacity"); _liveVisual.Opacity = 0; }
            LiveVideo.Visibility = Visibility.Collapsed;
            return;
        }

        var batch = _liveVisual!.Compositor.CreateScopedBatch(CompositionBatchTypes.Animation);
        FadeLive(visible: false);
        batch.End();
        batch.Completed += (_, _) => DispatcherQueue.TryEnqueue(() =>
        {
            if (token != _livePlayToken) return;   // 淡出期间又开始播了
            _player?.Pause();
            LiveVideo.Visibility = Visibility.Collapsed;
        });
    }

    private void FadeLive(bool visible)
    {
        if (_liveVisual is null) return;
        if (!Motion.Enabled) { _liveVisual.Opacity = visible ? 1 : 0; return; }
        _liveVisual.StartAnimation("Opacity", Motion.Scalar(_liveVisual.Compositor, _liveVisual.Opacity, visible ? 1 : 0, Motion.Fast));
    }

    private void OnLiveFailed(MediaPlayerError? error, string message)
    {
        StopLive(immediate: true);
        _loadedLivePath = null;
        if (_player is not null) _player.Source = null;
        LiveText.Text = L("实况 · 无法播放");
        // iPhone 默认用 HEVC 编码视频，系统没装 HEVC 视频扩展时就会解码失败
        var hint = error is MediaPlayerError.DecodingError or MediaPlayerError.SourceNotSupported
            ? L("可能需要从 Microsoft Store 安装「HEVC 视频扩展」。")
            : message;
        ToolTipService.SetToolTip(LiveButton, L($"无法播放实况视频\n{_livePath}\n{hint}"));
    }

    /// <summary>关闭查看器时：停掉并释放视频文件。</summary>
    private void UnloadLive()
    {
        StopLive(immediate: true);
        CancelHold();
        if (_player is not null) _player.Source = null;
        _loadedLivePath = null;
        _livePath = null;
        _livePhotoId = null;
        _effectClip = null;
        _liveEffect = LiveEffect.Live;
        LiveButton.Visibility = Visibility.Collapsed;
    }

    // ---------------- 触发方式 ----------------

    private void LiveButton_Click(object sender, RoutedEventArgs e)
    {
        if (IsEffectLoop) ToggleEffectPause();
        else PlayLive();
        Focus(FocusState.Programmatic);   // 焦点留在查看器上，方向键和 Esc 继续可用
    }

    private void LiveButton_PointerEntered(object sender, PointerRoutedEventArgs e)
    {
        if (e.Pointer.PointerDeviceType == PointerDeviceType.Mouse && !IsEffectLoop) PlayLive();
    }

    private void LiveButton_PointerExited(object sender, PointerRoutedEventArgs e)
    {
        if (e.Pointer.PointerDeviceType == PointerDeviceType.Mouse && !_holdPlaying && !IsEffectLoop) StopLive(immediate: false);
    }

    private void ImageHost_PointerPressed(object sender, PointerRoutedEventArgs e)
    {
        if (_subjectOpen) return;   // 主体模式里按住是拖出主体，不播实况
        if (_livePath is null || Scroller.ZoomFactor > 1.01f || _liveEffect != LiveEffect.Live) return;
        var pt = e.GetCurrentPoint(this);
        if (pt.PointerDeviceType == PointerDeviceType.Mouse && !pt.Properties.IsLeftButtonPressed) return;
        _pressPoint = pt.Position;
        _holdTimer ??= CreateHoldTimer();
        _holdTimer.Stop();
        _holdTimer.Start();
    }

    private DispatcherQueueTimer CreateHoldTimer()
    {
        var t = DispatcherQueue.CreateTimer();
        t.Interval = s_holdDelay;
        t.IsRepeating = false;
        t.Tick += (_, _) =>
        {
            _holdPlaying = true;
            PlayLive();
        };
        return t;
    }

    private void ImageHost_PointerMoved(object sender, PointerRoutedEventArgs e)
    {
        if (_subjectOpen) SubjectPointerMoved(e);
        if (_holdTimer is not { IsRunning: true }) return;
        var p = e.GetCurrentPoint(this).Position;
        if (Math.Abs(p.X - _pressPoint.X) > HoldSlop || Math.Abs(p.Y - _pressPoint.Y) > HoldSlop) _holdTimer.Stop();
    }

    private void ImageHost_PointerReleased(object sender, PointerRoutedEventArgs e)
    {
        bool wasHolding = _holdPlaying;
        CancelHold();
        if (wasHolding) StopLive(immediate: false);
    }

    private void CancelHold()
    {
        _holdTimer?.Stop();
        _holdPlaying = false;
    }
}
