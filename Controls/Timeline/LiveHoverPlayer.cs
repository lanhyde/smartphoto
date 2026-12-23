using System;
using System.IO;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.UI.Composition;
using Microsoft.UI.Dispatching;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Hosting;
using Microsoft.UI.Xaml.Media;
using Windows.Media.Core;
using Windows.Media.Playback;
using SmartPhoto.Core.Editing;
using SmartPhoto.Imaging;

namespace SmartPhoto.Controls.Timeline;

/// <summary>
/// 网格里的实况照片悬停播放：鼠标在实况照片上停 0.35 秒，格子里静音播放一遍实况视频，移开就停。
/// 整个时间线只有一个播放器和一个 MediaPlayerElement，悬停到哪个格子就挪到哪个格子里
/// （格子是复用的，不能每个格子各建一个播放器）。视频开始出画面才淡入，放完淡出回到照片。
/// 选了效果的（docs/design/live-effects.md 第 9 节）：循环、来回放做好的小视频，一直循环到移开；长曝光不播放（它就是一张图）。
/// </summary>
internal sealed class LiveHoverPlayer
{
    private static readonly TimeSpan s_hoverDelay = TimeSpan.FromMilliseconds(350);

    private readonly Func<long, string?> _resolver;
    private readonly Func<long, EditRecipe?>? _recipes;
    private readonly DispatcherQueue _dispatcher;
    private readonly DispatcherQueueTimer _timer;
    private MediaPlayer? _player;
    private MediaPlayerElement? _element;
    private Visual? _visual;
    private Panel? _host;
    private long _targetId = -1;
    private int _token;

    /// <param name="resolver">照片 id → 实况视频完整路径（不是实况为 null）。在后台线程调用。</param>
    /// <param name="recipes">照片 id → 编辑配方（看选了什么效果；null = 都当原样）。在后台线程调用。</param>
    public LiveHoverPlayer(Func<long, string?> resolver, DispatcherQueue dispatcher, Func<long, EditRecipe?>? recipes = null)
    {
        _resolver = resolver;
        _recipes = recipes;
        _dispatcher = dispatcher;
        _timer = dispatcher.CreateTimer();
        _timer.IsRepeating = false;
        _timer.Interval = s_hoverDelay;
        _timer.Tick += (_, _) => _ = StartAsync(_token);
    }

    /// <summary>鼠标进入一个实况照片格子。host 是格子的内容面板，视频插在照片上面、角标下面（下标 1）。</summary>
    public void Hover(long photoId, Panel host)
    {
        if (photoId == _targetId && host == _host) return;
        Stop();
        _targetId = photoId;
        _host = host;
        _timer.Start();
    }

    /// <summary>鼠标离开、格子被回收或换了照片：停止并把视频层拿走。</summary>
    public void Leave(long photoId)
    {
        if (photoId == _targetId) Stop();
    }

    public void Stop()
    {
        _token++;
        _timer.Stop();
        _targetId = -1;
        if (_player is not null)
        {
            _player.Pause();
            _player.Source = null;
        }
        if (_visual is not null)
        {
            _visual.StopAnimation("Opacity");
            _visual.Opacity = 0;
        }
        if (_element?.Parent is Panel p) p.Children.Remove(_element);
        _host = null;
    }

    private async Task StartAsync(int token)
    {
        long id = _targetId;
        if (id < 0 || _host is null) return;
        string? path;
        bool loop = false;
        try
        {
            path = await Task.Run(async () =>
            {
                if (_resolver(id) is not { } p || !File.Exists(p)) return null;
                EditRecipe? recipe = null;
                try { recipe = _recipes?.Invoke(id); } catch (Exception) { }
                switch (recipe?.LiveEffect)
                {
                    case LiveEffect.LongExposure:
                        return null;
                    case LiveEffect.Loop or LiveEffect.Bounce:
                        // 第一次要做一两秒；做不出来放原视频
                        if (await LiveEffectCache.ClipAsync(p, recipe, CancellationToken.None) is { } clip) { loop = true; return clip; }
                        return p;
                    default:
                        return p;
                }
            });
        }
        catch (Exception) { return; }
        if (path is null || token != _token || _host is not { } host) return;

        EnsurePlayer();
        if (_element!.Parent is Panel old && old != host) old.Children.Remove(_element);
        if (_element.Parent is null) host.Children.Insert(Math.Min(1, host.Children.Count), _element);
        _visual!.Opacity = 0;
        try
        {
            var file = await Windows.Storage.StorageFile.GetFileFromPathAsync(path);
            if (token != _token) return;
            _player!.Source = MediaSource.CreateFromStorageFile(file);
            _player.IsLoopingEnabled = loop;
            _player.Play();
        }
        catch (Exception)
        {
            if (token == _token) Stop();
        }
    }

    private void EnsurePlayer()
    {
        if (_player is not null) return;
        _player = new MediaPlayer { AutoPlay = false, IsLoopingEnabled = false, IsMuted = true };
        _player.CommandManager.IsEnabled = false;   // 不接管系统媒体键
        _player.MediaEnded += (_, _) => _dispatcher.TryEnqueue(() => Fade(0));
        _player.MediaFailed += (_, _) => _dispatcher.TryEnqueue(Stop);
        _player.PlaybackSession.PlaybackStateChanged += (s, _) =>
        {
            if (s.PlaybackState == MediaPlaybackState.Playing) _dispatcher.TryEnqueue(() => Fade(1));
        };
        _element = new MediaPlayerElement
        {
            Stretch = Stretch.UniformToFill,
            AreTransportControlsEnabled = false,
            IsHitTestVisible = false,
        };
        _element.SetMediaPlayer(_player);
        _visual = ElementCompositionPreview.GetElementVisual(_element);
        _visual.Opacity = 0;
    }

    private void Fade(float to)
    {
        if (_visual is null) return;
        if (!Motion.Enabled)
        {
            _visual.Opacity = to;
            return;
        }
        var c = _visual.Compositor;
        _visual.StartAnimation("Opacity", Motion.Scalar(c, _visual.Opacity, to, Motion.Fast));
    }
}
