using System;
using System.IO;
using System.Threading.Tasks;
using Microsoft.UI.Composition;
using Microsoft.UI.Dispatching;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Controls.Primitives;
using Microsoft.UI.Xaml.Hosting;
using Microsoft.UI.Xaml.Input;
using Windows.Media.Core;
using Windows.Media.Playback;
using Windows.Storage;
using Microsoft.Graphics.Canvas;
using SmartPhoto.Core.Editing;
using SmartPhoto.Imaging;

namespace SmartPhoto.Controls.Viewer;

/// <summary>
/// 查看器里的视频：
///   · 打开就自动播放（和 iOS 一样）；画面出来之前先垫着缩略图，出画面再淡入；
///   · 底部控制条：播放/暂停、进度（可拖动）、时间、静音；点画面或按空格也能播放/暂停；
///   · 左右翻页、关闭时停止并释放文件；放完停在最后一帧，再点播放从头开始。
/// 视频不支持缩放（ScrollViewer 的缩放关掉），双击不放大。
/// 编辑过的视频（docs/design/video-edit.md 第 4 节）：只放剪后那一段（进度条、时长也是那一段）；去掉了声音的静音、静音按钮变灰；
/// 转、裁、调色、滤镜改过的，一帧一帧按配方画在 <c>VideoCanvas</c> 上（<see cref="EditedVideoDrawer"/>）。
/// </summary>
public sealed partial class PhotoViewer
{
    private static bool s_videoMuted;   // 静音状态在视频之间保留（本次运行内）

    private MediaPlayer? _videoPlayer;
    private Visual? _videoVisual;
    private long? _videoPhotoId;         // 当前加载着的视频是哪一项（null = 没有）。看图模式下库外文件的 id 是负数，不能用 -1 当「没有」
    private bool _videoEnded;
    private int _videoToken;             // 换视频时加一，丢弃过期的异步回调
    private DispatcherQueueTimer? _videoTimer;
    private bool _updatingSlider;        // 定时刷新进度条时不要当成用户拖动
    private bool _sliderDragging;
    private EditedVideoDrawer? _videoDrawer;   // 边放边画（编辑过转裁调色滤镜的视频）
    private CanvasSwapChain? _videoChain;
    private bool _videoMutedByEdit;            // 这段视频去掉了声音

    private bool IsVideoShown => _videoPhotoId is not null;

    private void EnsureVideoPlayer()
    {
        if (_videoPlayer is not null) return;
        _videoPlayer = new MediaPlayer { AutoPlay = false, IsLoopingEnabled = false, IsMuted = s_videoMuted };
        _videoPlayer.CommandManager.IsEnabled = false;   // 不接管系统媒体键 / 不出现在系统媒体浮窗里
        _videoPlayer.MediaEnded += (_, _) => DispatcherQueue.TryEnqueue(() =>
        {
            _videoEnded = true;
            UpdateVideoChrome();
        });
        _videoPlayer.MediaFailed += (_, e) => DispatcherQueue.TryEnqueue(() => OnVideoFailed(e.Error, e.ErrorMessage));
        _videoPlayer.PlaybackSession.PlaybackStateChanged += (s, _) =>
        {
            var state = s.PlaybackState;
            DispatcherQueue.TryEnqueue(() =>
            {
                if (!IsVideoShown) return;
                if (state == MediaPlaybackState.Playing) ShowVideoSurface();
                UpdateVideoChrome();
            });
        };
        VideoView.SetMediaPlayer(_videoPlayer);
        _videoVisual = ElementCompositionPreview.GetElementVisual(VideoView);
        _videoVisual.Opacity = 0;

        _videoTimer = DispatcherQueue.CreateTimer();
        _videoTimer.Interval = TimeSpan.FromMilliseconds(200);
        _videoTimer.Tick += (_, _) => UpdateVideoPosition();

        // Slider 自己会处理指针事件（拖滑块），要收到已处理的事件才知道用户正在拖
        VideoSlider.AddHandler(PointerPressedEvent, new PointerEventHandler(VideoSlider_PointerPressed), handledEventsToo: true);
        VideoSlider.AddHandler(PointerReleasedEvent, new PointerEventHandler(VideoSlider_PointerReleased), handledEventsToo: true);
        VideoSlider.AddHandler(PointerCaptureLostEvent, new PointerEventHandler(VideoSlider_PointerReleased), handledEventsToo: true);
    }

    /// <summary>ShowAtAsync 遇到视频时调用：垫上缩略图，打开视频文件并自动播放。</summary>
    private async void ShowVideo(long photoId, string path)
    {
        if (_videoPhotoId == photoId) return;   // 同一个视频（窗口改变大小重排）：继续播
        UnloadVideo();
        EnsureVideoPlayer();
        _videoPhotoId = photoId;
        _videoEnded = false;
        int token = ++_videoToken;

        if (Scroller.ZoomFactor <= 1.001f) Scroller.ZoomMode = ZoomMode.Disabled;   // 前一张放大着：见 EnsureZoomResetAsync
        UpdateZoomBar();
        VideoBar.Visibility = Visibility.Visible;
        VideoSlider.Value = 0;
        VideoSlider.Maximum = 1;
        VideoPositionText.Text = "0:00";
        VideoDurationText.Text = _index.Photos[_current].ShownDurationMs > 0
            ? Timeline.PhotoCell.FormatDuration(_index.Photos[_current].ShownDurationMs) : "";
        UpdateVideoChrome();

        try
        {
            var photo = _index.Photos[_current];
            var recipe = (await Task.Run(() => GetRecipe(photoId)))?.ForVideo();
            var file = await StorageFile.GetFileFromPathAsync(path);
            if (token != _videoToken || !IsOpen) return;
            _currentRecipe = recipe is { IsIdentity: false } ? recipe : null;
            SetEditedState(_currentRecipe is not null);
            var source = MediaSource.CreateFromStorageFile(file);
            // 剪过：只放那一段（播放器的时间从剪的开头算，时长就是剪后的，放到剪的结尾算放完）
            if (recipe is { Video.IsTrimmed: true } && photo.DurationMs > 0)
            {
                var (s, e) = VideoTrim.Range(recipe.Video, photo.DurationMs);
                _videoPlayer!.Source = new MediaPlaybackItem(source, TimeSpan.FromMilliseconds(s), TimeSpan.FromMilliseconds(e - s));
            }
            else _videoPlayer!.Source = source;
            _videoMutedByEdit = recipe?.Video.Muted == true;
            _videoPlayer.IsMuted = _videoMutedByEdit || s_videoMuted;
            if (recipe is { NeedsVideoDrawing: true }) StartVideoDrawing(recipe, photo);
            UpdateVideoChrome();
            _videoPlayer.Play();
            _videoTimer!.Start();
            // 没装 HEVC 视频扩展时 HEVC 视频不报错，只是画面全黑：自己查出来，提示去装
            if (!await HevcVideo.HasDecoderAsync() && await HevcVideo.IsHevcAsync(file) && token == _videoToken && IsOpen)
            {
                _videoPlayer.Pause();
                OnVideoFailed(MediaPlayerError.DecodingError, "");
            }
        }
        catch (Exception ex)
        {
            if (token == _videoToken) OnVideoFailed(null, File.Exists(path) ? ex.Message : L("文件已不存在"));
        }
    }

    /// <summary>出画面了：视频层淡入盖住缩略图。</summary>
    private void ShowVideoSurface()
    {
        if (_videoDrawer is not null)
        {
            if (VideoCanvas.Visibility == Visibility.Visible) return;
            VideoCanvas.Visibility = Visibility.Visible;
            var canvasVisual = ElementCompositionPreview.GetElementVisual(VideoCanvas);
            if (!Motion.Enabled) { canvasVisual.Opacity = 1; return; }
            canvasVisual.StartAnimation("Opacity", Motion.Scalar(canvasVisual.Compositor, 0, 1, Motion.Fast));
            return;
        }
        if (_videoVisual is null || VideoView.Visibility == Visibility.Visible) return;
        VideoView.Visibility = Visibility.Visible;
        if (!Motion.Enabled) { _videoVisual.Opacity = 1; return; }
        _videoVisual.StartAnimation("Opacity", Motion.Scalar(_videoVisual.Compositor, 0, 1, Motion.Fast));
    }

    /// <summary>
    /// 转、裁、调色、滤镜改过：播放器每出一帧按配方画到 <c>VideoCanvas</c> 上。画面的比例按编辑后的算（裁过、转过的不一样）。
    /// </summary>
    private void StartVideoDrawing(EditRecipe recipe, Core.Timeline.TimelinePhoto photo)
    {
        StopVideoDrawing();
        bool swap = photo.Orientation is >= 5 and <= 8;
        int w = swap ? photo.Height : photo.Width, h = swap ? photo.Width : photo.Height;
        if (w > 0 && h > 0)
        {
            var size = EditPipeline.OutputSize(w, h, recipe.Geometry, applyCrop: true);
            _origW = (uint)Math.Max(1, Math.Round(size.Width));
            _origH = (uint)Math.Max(1, Math.Round(size.Height));
            LayoutHost();
        }
        _videoDrawer = new EditedVideoDrawer(_videoPlayer!, CanvasDevice.GetSharedDevice(), recipe, w, h);
        _videoDrawer.FrameDrawn += OnVideoFrameDrawn;
        ElementCompositionPreview.GetElementVisual(VideoCanvas).Opacity = 0;
        ResizeVideoChain();
    }

    private void OnVideoFrameDrawn()
    {
        // 第一帧画出来了：淡入（播放器的线程上来的）
        DispatcherQueue.TryEnqueue(() => { if (_videoDrawer is not null && IsVideoShown) ShowVideoSurface(); });
    }

    private void StopVideoDrawing()
    {
        if (_videoDrawer is null) return;
        _videoDrawer.FrameDrawn -= OnVideoFrameDrawn;
        _videoDrawer.Dispose();
        _videoDrawer = null;
        VideoCanvas.SwapChain = null;
        _videoChain?.Dispose();
        _videoChain = null;
        VideoCanvas.Visibility = Visibility.Collapsed;
    }

    /// <summary>交换链跟着画面大小走（物理像素）。</summary>
    private void ResizeVideoChain()
    {
        if (_videoDrawer is null) return;
        double rs = XamlRoot?.RasterizationScale ?? 1.0;
        double w = VideoCanvas.ActualWidth > 0 ? VideoCanvas.ActualWidth : ImageHost.Width;
        double h = VideoCanvas.ActualHeight > 0 ? VideoCanvas.ActualHeight : ImageHost.Height;
        if (double.IsNaN(w) || double.IsNaN(h) || w <= 0 || h <= 0) return;
        if (_videoChain is null)
        {
            _videoChain = new CanvasSwapChain(CanvasDevice.GetSharedDevice(), (float)w, (float)h, (float)(96 * rs));
            VideoCanvas.SwapChain = _videoChain;
        }
        else _videoChain.ResizeBuffers((float)w, (float)h, (float)(96 * rs));
        _videoDrawer.SetSwapChain(_videoChain);
        _videoDrawer.Redraw();
    }

    private void VideoCanvas_SizeChanged(object sender, SizeChangedEventArgs e) => ResizeVideoChain();

    /// <summary>换到照片、翻到别的视频、关闭时：停止播放，释放文件，恢复照片用的状态。</summary>
    private void UnloadVideo()
    {
        _videoToken++;
        _videoTimer?.Stop();
        if (_videoPlayer is not null)
        {
            _videoPlayer.Pause();
            _videoPlayer.Source = null;
        }
        if (_videoVisual is not null) { _videoVisual.StopAnimation("Opacity"); _videoVisual.Opacity = 0; }
        StopVideoDrawing();
        _videoMutedByEdit = false;
        VideoView.Visibility = Visibility.Collapsed;
        VideoBar.Visibility = Visibility.Collapsed;
        VideoPlayOverlay.Visibility = Visibility.Collapsed;
        Scroller.ZoomMode = ZoomMode.Enabled;
        _videoPhotoId = null;
        _videoEnded = false;
        UpdateZoomBar();
    }

    /// <summary>关闭动画开始时：先暂停，画面留着跟照片一起飞回去。</summary>
    private void PauseVideoForClose()
    {
        _videoTimer?.Stop();
        _videoPlayer?.Pause();
    }

    private void ToggleVideoPlayback()
    {
        if (_videoPlayer is null || !IsVideoShown) return;
        var session = _videoPlayer.PlaybackSession;
        if (session.PlaybackState == MediaPlaybackState.Playing)
        {
            _videoPlayer.Pause();
        }
        else
        {
            // 放完了再点播放：从头开始
            if (_videoEnded || (session.NaturalDuration > TimeSpan.Zero && session.Position >= session.NaturalDuration - TimeSpan.FromMilliseconds(100)))
                session.Position = TimeSpan.Zero;
            _videoEnded = false;
            _videoPlayer.Play();
            _videoTimer?.Start();
        }
        UpdateVideoChrome();
    }

    private void OnVideoFailed(MediaPlayerError? error, string message)
    {
        _videoTimer?.Stop();
        VideoBar.Visibility = Visibility.Collapsed;
        VideoPlayOverlay.Visibility = Visibility.Collapsed;
        // iPhone 新机型默认用 HEVC 编码，系统没装 HEVC 视频扩展时解不了
        var hint = error is MediaPlayerError.DecodingError or MediaPlayerError.SourceNotSupported
            ? L("可能需要从 Microsoft Store 安装「HEVC 视频扩展」。")
            : message;
        ErrorText.Text = L($"无法播放此视频\n{hint}");
        ErrorText.Visibility = Visibility.Visible;
    }

    // ---------------- 控制条 ----------------

    private void UpdateVideoChrome()
    {
        if (_videoPlayer is null) return;
        var state = _videoPlayer.PlaybackSession.PlaybackState;
        bool playing = state is MediaPlaybackState.Playing or MediaPlaybackState.Opening or MediaPlaybackState.Buffering;
        VideoPlayIcon.Glyph = playing ? "" : "";   // 暂停 / 播放
        ToolTipService.SetToolTip(VideoPlayButton, playing ? L("暂停 (空格)") : L("播放 (空格)"));
        VideoPlayOverlay.Visibility = IsVideoShown && !playing && ErrorText.Visibility != Visibility.Visible ? Visibility.Visible : Visibility.Collapsed;   // 放不了时不盖住提示
        VideoMuteIcon.Glyph = _videoPlayer.IsMuted ? "" : "";
        VideoMuteButton.IsEnabled = !_videoMutedByEdit;
        ToolTipService.SetToolTip(VideoMuteButton, _videoMutedByEdit ? L("此视频已移除声音") : _videoPlayer.IsMuted ? L("取消静音 (M)") : L("静音 (M)"));
        UpdateVideoPosition();
    }

    private void UpdateVideoPosition()
    {
        if (_videoPlayer is null || _sliderDragging) return;
        var session = _videoPlayer.PlaybackSession;
        var total = session.NaturalDuration;
        var pos = _videoEnded ? total : session.Position;
        _updatingSlider = true;
        if (total > TimeSpan.Zero)
        {
            VideoSlider.Maximum = total.TotalSeconds;
            VideoSlider.Value = Math.Clamp(pos.TotalSeconds, 0, total.TotalSeconds);
            VideoDurationText.Text = Timeline.PhotoCell.FormatDuration((int)total.TotalMilliseconds);
        }
        _updatingSlider = false;
        VideoPositionText.Text = FormatPosition(pos);
    }

    /// <summary>进度：不四舍五入（「0:00」→「0:01」要在真的过了一秒时才跳）。</summary>
    private static string FormatPosition(TimeSpan t) =>
        t.TotalHours >= 1 ? $"{(int)t.TotalHours}:{t.Minutes:00}:{t.Seconds:00}" : $"{t.Minutes}:{t.Seconds:00}";

    private void VideoSlider_ValueChanged(object sender, RangeBaseValueChangedEventArgs e)
    {
        if (_updatingSlider || _videoPlayer is null) return;
        _videoEnded = false;
        _videoPlayer.PlaybackSession.Position = TimeSpan.FromSeconds(e.NewValue);
        VideoPositionText.Text = FormatPosition(TimeSpan.FromSeconds(e.NewValue));
    }

    private void VideoSlider_PointerPressed(object sender, PointerRoutedEventArgs e) => _sliderDragging = true;

    private void VideoSlider_PointerReleased(object sender, PointerRoutedEventArgs e)
    {
        _sliderDragging = false;
        Focus(FocusState.Programmatic);   // 焦点回到查看器，方向键和 Esc 继续可用
    }

    private void VideoPlay_Click(object sender, RoutedEventArgs e)
    {
        ToggleVideoPlayback();
        Focus(FocusState.Programmatic);
    }

    private void VideoMute_Click(object sender, RoutedEventArgs e)
    {
        ToggleVideoMute();
        Focus(FocusState.Programmatic);
    }

    private void ToggleVideoMute()
    {
        if (_videoPlayer is null || _videoMutedByEdit) return;
        s_videoMuted = !_videoPlayer.IsMuted;
        _videoPlayer.IsMuted = s_videoMuted;
        UpdateVideoChrome();
    }

    private void ImageHost_Tapped(object sender, TappedRoutedEventArgs e)
    {
        Focus(FocusState.Programmatic);   // 点画面后键盘仍然归查看器
        if (_subjectOpen) { SubjectTapped(e); return; }
        if (!IsVideoShown) return;
        e.Handled = true;
        ToggleVideoPlayback();
    }
}
