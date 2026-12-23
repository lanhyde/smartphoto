using System;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.UI.Dispatching;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Controls.Primitives;
using Microsoft.UI.Xaml.Input;
using Microsoft.UI.Xaml.Media;
using Microsoft.UI.Xaml.Media.Imaging;
using SmartPhoto.Imaging;
using Windows.Media.Core;
using Windows.Media.Playback;
using Windows.Storage;

using SmartPhoto.Core.Editing;

namespace SmartPhoto.Controls.Editor;

/// <summary>
/// 编辑器的「实况」页：从实况照片的视频里挑一帧当主照片（iOS 的「设为主照片」）。
///   · 胶片条：视频均匀取 10 帧，点哪里跳到哪里；
///   · 拖滑块：先直接显示视频画面（跟手，不带编辑效果），停下 0.25 秒后再精确取那一帧、套上编辑效果；
///   · 「设为主照片」把当前帧写进配方（KeyFrameMs），「使用原照片」去掉。
/// 只改配方，视频和原照片都不动。
/// </summary>
public sealed partial class PhotoEditor
{
    private const int FilmFrames = 10;
    private static readonly TimeSpan s_frameDebounce = TimeSpan.FromMilliseconds(250);

    private string? _livePath;
    private double _liveMaxSide;
    private int _videoW, _videoH;           // 视频显示尺寸（= 视频帧当主照片时的原分辨率）
    private TimeSpan _videoDuration;
    private uint _stillFullW, _stillFullH;   // 原照片的原分辨率（提示用）
    private SourceSlot? _keyFrame;           // 配方里选定的那一帧
    private SourceSlot? _candidate;          // 实况页里正在看的那一帧（还没「设为主照片」）
    private MediaPlayer? _scrubPlayer;
    private bool _filmLoaded;
    private bool _liveInfoLoaded;
    private CancellationTokenSource? _frameCts;
    private DispatcherQueueTimer? _frameTimer;
    private int _liveGeneration;             // 换照片/关闭时加一，丢弃过期的异步结果

    /// <summary>打开、关闭编辑器时调用：清掉上一张的实况状态。path 为 null 表示不是实况照片。</summary>
    private void ResetLive(string? path, double maxSide)
    {
        _liveGeneration++;
        _frameCts?.Cancel();
        _frameTimer?.Stop();
        _keyFrame?.Dispose(); _keyFrame = null;
        _candidate?.Dispose(); _candidate = null;
        if (_scrubPlayer is not null)
        {
            _scrubPlayer.Pause();
            _scrubPlayer.Source = null;
        }
        ScrubVideo.Visibility = Visibility.Collapsed;
        ResetEffects();
        FilmStrip.Children.Clear();
        FilmStrip.ColumnDefinitions.Clear();
        _filmLoaded = false;
        _liveInfoLoaded = false;
        _livePath = path;
        _liveMaxSide = maxSide;
        _stillFullW = _stillFullH = 0;
        LiveTab.Visibility = path is null ? Visibility.Collapsed : Visibility.Visible;
        LiveStatusText.Text = "";
        FrameTimeText.Text = "";
    }

    private async Task<bool> EnsureLiveInfoAsync()
    {
        if (_liveInfoLoaded) return true;
        if (_livePath is not { } path) return false;
        int gen = _liveGeneration;
        try
        {
            var (w, h, d) = await Task.Run(() => VideoFrames.GetInfoAsync(path, CancellationToken.None));
            if (gen != _liveGeneration) return false;
            _videoW = w;
            _videoH = h;
            _videoDuration = d;
            _liveInfoLoaded = true;
            return true;
        }
        catch (Exception ex)
        {
            if (gen == _liveGeneration) LiveStatusText.Text = L($"无法读取实况视频：{ex.Message}");
            return false;
        }
    }

    /// <summary>按预览大小取第 ms 毫秒的一帧，并上传到 GPU。失败返回 null。</summary>
    private async Task<SourceSlot?> LoadFrameAsync(int ms, CancellationToken ct)
    {
        if (_livePath is not { } path || !await EnsureLiveInfoAsync()) return null;
        int gen = _liveGeneration;
        double s = Math.Min(1.0, _liveMaxSide / Math.Max(_videoW, _videoH));
        int w = (int)Math.Round(_videoW * s), h = (int)Math.Round(_videoH * s);
        try
        {
            var bmp = await Task.Run(() => VideoFrames.GetFrameAsync(path, ms, w, h, ct), ct);
            if (ct.IsCancellationRequested || gen != _liveGeneration) { bmp.Dispose(); return null; }
            var slot = new SourceSlot(ms, bmp);
            slot.Upload(Preview.Device);
            return slot;
        }
        catch (OperationCanceledException) { return null; }
        catch (Exception ex)
        {
            if (gen == _liveGeneration) LiveStatusText.Text = L($"无法从视频中提取帧：{ex.Message}");
            return null;
        }
    }

    // ---------------- 进入 / 离开实况页 ----------------

    private async void EnterLive()
    {
        int gen = _liveGeneration;
        if (!await EnsureLiveInfoAsync() || gen != _liveGeneration || _mode != Mode.Live) return;

        _syncing = true;
        FrameSlider.Maximum = Math.Max(1, Math.Round(_videoDuration.TotalMilliseconds) - 1);
        // 没选过时停在中间：实况照片的原照片大约在视频中间那一刻
        FrameSlider.Value = _recipe.KeyFrameMs ?? Math.Round(FrameSlider.Maximum / 2);
        _syncing = false;
        UpdateFrameTime();
        UpdateLiveStatus();

        EnterEffects(gen);
        EnsureScrubPlayer();
        if (!_filmLoaded) await LoadFilmStripAsync(gen);
    }

    private void LeaveLive()
    {
        _frameTimer?.Stop();
        _frameCts?.Cancel();
        _candidate?.Dispose();
        _candidate = null;
        ScrubVideo.Visibility = Visibility.Collapsed;
        _scrubPlayer?.Pause();
        StopEffectVideo();
        StopHoverVideo();
    }

    private async void EnsureScrubPlayer()
    {
        if (_livePath is not { } path) return;
        if (_scrubPlayer is null)
        {
            _scrubPlayer = new MediaPlayer { AutoPlay = false, IsMuted = true };
            _scrubPlayer.CommandManager.IsEnabled = false;
            ScrubVideo.SetMediaPlayer(_scrubPlayer);
        }
        if (_scrubPlayer.Source is not null) return;
        try
        {
            var file = await StorageFile.GetFileFromPathAsync(path);
            if (_livePath == path) _scrubPlayer.Source = MediaSource.CreateFromStorageFile(file);
        }
        catch (Exception) { /* 拖动时没有跟手的画面，松手后照样能取帧 */ }
    }

    private async Task LoadFilmStripAsync(int gen)
    {
        if (_livePath is not { } path) return;
        _filmLoaded = true;
        FilmLoading.IsActive = true;
        try
        {
            double rs = XamlRoot?.RasterizationScale ?? 1.0;
            int h = (int)Math.Round(64 * rs);
            int w = Math.Max(2, (int)Math.Round(h * (double)_videoW / Math.Max(1, _videoH)));
            var times = new TimeSpan[FilmFrames];
            for (int i = 0; i < FilmFrames; i++)
                times[i] = TimeSpan.FromMilliseconds(_videoDuration.TotalMilliseconds * (i + 0.5) / FilmFrames);
            var frames = await Task.Run(() => VideoFrames.GetFramesAsync(path, times, w, h, CancellationToken.None));
            if (gen != _liveGeneration) { foreach (var f in frames) f.Dispose(); return; }

            for (int i = 0; i < frames.Length; i++)
            {
                FilmStrip.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
                var image = new Image { Stretch = Stretch.UniformToFill };
                Grid.SetColumn(image, i);
                FilmStrip.Children.Add(image);
                var src = new SoftwareBitmapSource();
                using (var f = frames[i]) await src.SetBitmapAsync(f);
                image.Source = src;
            }
        }
        catch (Exception)
        {
            _filmLoaded = false;   // 下次进来再试
        }
        finally
        {
            if (gen == _liveGeneration) FilmLoading.IsActive = false;
        }
    }

    // ---------------- 选帧 ----------------

    private void FilmStrip_Tapped(object sender, TappedRoutedEventArgs e)
    {
        double x = e.GetPosition(FilmStripHost).X;
        double w = FilmStripHost.ActualWidth;
        if (w > 0) FrameSlider.Value = Math.Round(Math.Clamp(x / w, 0, 1) * FrameSlider.Maximum);
    }

    private void FrameSlider_ValueChanged(object sender, RangeBaseValueChangedEventArgs e)
    {
        UpdateFrameTime();
        if (_syncing || _mode != Mode.Live) return;

        // 挑主照片时不放循环、来回（盖在上面看不见挑的帧）
        StopEffectVideo();
        // 跟手：直接让视频跳到这个时间（不带编辑效果）
        if (_scrubPlayer?.Source is not null)
        {
            _scrubPlayer.PlaybackSession.Position = TimeSpan.FromMilliseconds(e.NewValue);
            ScrubVideo.Visibility = Visibility.Visible;
        }
        // 停下来之后再精确取帧
        _frameTimer ??= CreateFrameTimer();
        _frameTimer.Stop();
        _frameTimer.Start();
        UpdateLiveStatus();
    }

    private DispatcherQueueTimer CreateFrameTimer()
    {
        var t = DispatcherQueue.CreateTimer();
        t.Interval = s_frameDebounce;
        t.IsRepeating = false;
        t.Tick += async (_, _) => await LoadCandidateAsync((int)FrameSlider.Value);
        return t;
    }

    private async Task LoadCandidateAsync(int ms)
    {
        _frameCts?.Cancel();
        var cts = new CancellationTokenSource();
        _frameCts = cts;
        LoadingRing.IsActive = true;
        var slot = await LoadFrameAsync(ms, cts.Token);
        if (_frameCts == cts) LoadingRing.IsActive = false;
        if (slot is null) return;
        if (cts.IsCancellationRequested || _mode != Mode.Live || (int)FrameSlider.Value != ms) { slot.Dispose(); return; }
        _candidate?.Dispose();
        _candidate = slot;
        ScrubVideo.Visibility = Visibility.Collapsed;   // 换成带编辑效果的精确帧
        Preview.Invalidate();
        UpdateLiveStatus();
    }

    private async void SetKeyFrame_Click(object sender, RoutedEventArgs e)
    {
        int ms = (int)FrameSlider.Value;
        if (_candidate is not { } c || c.Ms != ms)
        {
            // 还没取到这一帧（刚拖完就点了）：先取
            await LoadCandidateAsync(ms);
            if (_candidate is not { } c2 || c2.Ms != ms) return;
        }
        // 修补是在原照片上做的：换主照片先确认，换了就去掉（docs/design/retouch.md 第 2 节）
        if (!await ConfirmDropRetouchAsync(longExposure: false)) return;
        if (_candidate is not { } c3 || c3.Ms != ms) return;
        _keyFrame?.Dispose();
        _keyFrame = _candidate;
        _candidate = null;
        Apply(null, _recipe with { KeyFrameMs = ms, Retouch = RetouchSettings.None });
        Changed();
        UpdateLiveStatus();
    }

    private void UseOriginal_Click(object sender, RoutedEventArgs e)
    {
        _frameTimer?.Stop();
        _frameCts?.Cancel();
        _candidate?.Dispose();
        _candidate = null;
        ScrubVideo.Visibility = Visibility.Collapsed;
        Apply(null, _recipe with { KeyFrameMs = null });
        Changed();
        UpdateLiveStatus();
    }

    // ---------------- 显示 ----------------

    private void UpdateFrameTime()
    {
        double ms = FrameSlider.Value;
        FrameTimeText.Text = L($"{ms / 1000:0.00} 秒 / {_videoDuration.TotalSeconds:0.00} 秒");
        double w = FilmStripHost.ActualWidth;
        if (w > 0 && FrameSlider.Maximum > 0)
            FilmCursor.Margin = new Thickness(Math.Clamp(ms / FrameSlider.Maximum * w - 1.5, 0, w - 3), 0, 0, 0);
    }

    private void UpdateLiveStatus()
    {
        if (_livePath is null) return;
        UpdateEffectUi();
        var original = _stillFullW > 0 ? L($"原照片 {_stillFullW}×{_stillFullH}") : L("原照片");
        var video = _videoW > 0 ? $"{_videoW}×{_videoH}" : "";
        LiveStatusText.Text = _recipe.KeyFrameMs is { } km
            ? L($"主照片：视频第 {km / 1000.0:0.00} 秒（{video}；{original}）")
            : L($"主照片：原照片{(_stillFullW > 0 ? L($"（{_stillFullW}×{_stillFullH}）") : "")}");
        SetKeyFrameButton.IsEnabled = _recipe.KeyFrameMs != (int)FrameSlider.Value;
        UseOriginalButton.IsEnabled = _recipe.KeyFrameMs is not null;
    }
}
