using System;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.Graphics.Canvas;
using Microsoft.Graphics.Canvas.UI.Xaml;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Input;
using Microsoft.UI.Xaml.Media;
using Microsoft.UI.Xaml.Media.Imaging;
using SmartPhoto.Core.Editing;
using SmartPhoto.Imaging;
using Windows.Graphics.DirectX;
using Windows.Media.Core;
using Windows.Media.Playback;
using Windows.Storage;

namespace SmartPhoto.Controls.Editor;

/// <summary>
/// 编辑视频（docs/design/video-edit.md 第 5、6、9 节）：
///   · 「剪辑」页：胶片条两头的把手剪头尾（拖的时候画面跟着跳到那一帧，松手后从剪的开头接着放）、去掉声音、存这一帧为照片；
///   · 「调整」「滤镜」「裁剪」和照片一样；修补、实况页不出现；
///   · 预览：播放器每出一帧拷到 <see cref="_videoFrame"/>（和第一帧一样大），预览按配方画它，所以播放时、暂停时看到的都是改好的样子。
/// 别的照片用的东西（滤镜小样、直方图、裁剪比例）用剪的开头那一帧（<c>_still</c>）。
/// </summary>
public sealed partial class PhotoEditor
{
    private bool _isVideo;
    private MediaPlayer? _clipPlayer;
    private CanvasRenderTarget? _videoFrame;        // 播放器的当前帧（预览的源图）
    private bool _videoHasFrame;
    private readonly object _videoLock = new();
    private double _videoMs;                         // 视频时长（毫秒）
    private double _videoFps = 30;
    private int _videoPixelW, _videoPixelH;          // 预览帧的大小
    private bool _clipEnded;                         // 放到剪的结尾停下了：再按播放从剪的开头放
    private int _clipGeneration;
    private EditRecipe? _trimBefore;                 // 拖把手之前的配方（松手时记一步撤销）
    private enum TrimDrag { None, Start, End, Playhead }
    private TrimDrag _trimDrag;
    private bool _wasPlayingBeforeDrag;

    /// <summary>「存这一帧为照片」：(原视频上的毫秒, 现在的配方) → 存好的文件名。外面（查看器）知道拍摄时间和位置。出错抛异常。</summary>
    public Func<int, EditRecipe, Task<string>>? SaveFrameHandler { get; set; }

    public bool IsVideo => _isVideo;

    /// <param name="durationMs">视频时长（数据库里的；打开后以播放器的为准）。</param>
    public async Task OpenVideoAsync(string path, string title, EditRecipe? recipe, double maxSide)
    {
        _loadCts?.Cancel();
        var cts = new CancellationTokenSource();
        _loadCts = cts;
        CloseVideo();
        _isVideo = true;
        int gen = ++_clipGeneration;

        _recipe = (recipe ?? EditRecipe.Identity).ForVideo().Normalized();
        _openedWithRetouch = false;
        ClearHistory();
        _lockRatio = null;
        _comparing = false;
        TitleText.Text = title;
        ClearSource();
        ResetLive(null, 0);
        ResetRetouch(path);
        ResetAuto(null);
        ShowVideoTabs(true);
        Tabs.SelectedItem = ClipTab;
        SetMode(Mode.Clip);
        SyncControls();
        ErrorText.Visibility = Visibility.Collapsed;
        SaveFrameText.Visibility = Visibility.Collapsed;
        HdrNoteText.Visibility = Visibility.Collapsed;
        NoAudioText.Visibility = Visibility.Collapsed;
        MuteSwitch.IsEnabled = true;
        DoneButton.IsEnabled = false;
        Visibility = Visibility.Visible;
        Focus(FocusState.Programmatic);

        LoadingRing.IsActive = true;
        try
        {
            var (vw, vh, duration) = await VideoFrames.GetInfoAsync(path, cts.Token);
            if (cts.IsCancellationRequested) return;
            _videoMs = duration.TotalMilliseconds;
            double scale = Math.Min(1.0, maxSide / Math.Max(vw, vh));
            _videoPixelW = Math.Max(2, (int)Math.Round(vw * scale));
            _videoPixelH = Math.Max(2, (int)Math.Round(vh * scale));
            int startMs = (int)VideoTrim.Range(_recipe.Video, _videoMs).Start;
            var first = await VideoFrames.GetFrameAsync(path, startMs, _videoPixelW, _videoPixelH, cts.Token);
            if (cts.IsCancellationRequested) { first.Dispose(); return; }
            _still = new SourceSlot(-1, first);
            _still.Upload(Preview.Device);
            CreateVideoFrame(Preview.Device);

            var file = await StorageFile.GetFileFromPathAsync(path);
            if (cts.IsCancellationRequested) return;
            var item = new MediaPlaybackItem(MediaSource.CreateFromStorageFile(file));
            var player = new MediaPlayer { AutoPlay = false, IsMuted = _recipe.Video.Muted, IsVideoFrameServerEnabled = true };
            player.CommandManager.IsEnabled = false;
            player.VideoFrameAvailable += OnClipFrame;
            player.MediaOpened += (p, _) => DispatcherQueue.TryEnqueue(() => OnClipOpened(p, item, gen));
            player.MediaFailed += (_, e) => DispatcherQueue.TryEnqueue(() =>
            {
                if (gen != _clipGeneration) return;
                ErrorText.Text = L($"无法播放此视频\n{e.ErrorMessage}");
                ErrorText.Visibility = Visibility.Visible;
            });
            _clipPlayer = player;
            player.Source = item;

            DoneButton.IsEnabled = true;
            UpdateTrimLayout();
            _ = LoadTrimStripAsync(path, gen);
            Preview.Invalidate();
        }
        catch (OperationCanceledException) { }
        catch (Exception ex)
        {
            ErrorText.Text = L($"无法打开此视频\n{ex.Message}");
            ErrorText.Visibility = Visibility.Visible;
        }
        finally
        {
            if (_loadCts == cts) LoadingRing.IsActive = false;
        }
    }

    private void OnClipOpened(MediaPlayer player, MediaPlaybackItem item, int gen)
    {
        if (gen != _clipGeneration || player != _clipPlayer) return;
        var session = player.PlaybackSession;
        if (session.NaturalDuration.TotalMilliseconds > 0) _videoMs = session.NaturalDuration.TotalMilliseconds;
        try
        {
            if (item.VideoTracks.Count > 0)
            {
                var props = item.VideoTracks[0].GetEncodingProperties();
                if (props.FrameRate.Denominator > 0 && props.FrameRate.Numerator > 0)
                    _videoFps = props.FrameRate.Numerator / (double)props.FrameRate.Denominator;
                // 传输函数（MF_MT_TRANSFER_FUNCTION）：15 = PQ（HDR10）、16 = HLG
                if (props.Properties.TryGetValue(new Guid("5fb0fce9-be5c-4935-a811-ec838f8eed93"), out var tf) && Convert.ToInt32(tf) is 15 or 16)
                    HdrNoteText.Visibility = Visibility.Visible;
            }
        }
        catch (Exception) { /* 拿不到就按 30 帧算、不提示 HDR */ }
        bool hasAudio = item.AudioTracks.Count > 0;
        NoAudioText.Visibility = hasAudio ? Visibility.Collapsed : Visibility.Visible;
        MuteSwitch.IsEnabled = hasAudio;
        session.Position = TimeSpan.FromMilliseconds(VideoTrim.Range(_recipe.Video, _videoMs).Start);
        UpdateTrimLayout();
    }

    /// <summary>播放器出了一帧（播放器的线程）：拷下来，预览重画。</summary>
    private void OnClipFrame(MediaPlayer sender, object args)
    {
        lock (_videoLock)
        {
            if (_videoFrame is null || sender != _clipPlayer) return;
            try
            {
                sender.CopyFrameToVideoSurface(_videoFrame);
                _videoHasFrame = true;
            }
            catch (Exception) { return; }   // 正在关、显卡重置：这一帧不要了
        }
        DispatcherQueue.TryEnqueue(() =>
        {
            if (!_isVideo) return;
            Preview.Invalidate();
            UpdatePlayhead();
            StopAtTrimEnd();
        });
    }

    private void CreateVideoFrame(CanvasDevice device)
    {
        lock (_videoLock)
        {
            _videoFrame?.Dispose();
            _videoFrame = _videoPixelW > 0
                ? new CanvasRenderTarget(device, _videoPixelW, _videoPixelH, 96, DirectXPixelFormat.B8G8R8A8UIntNormalized, CanvasAlphaMode.Premultiplied)
                : null;
            _videoHasFrame = false;
        }
    }

    /// <summary>预览的源图：视频有当前帧时用它（和 <c>_still</c> 一样大，配方的坐标不变）。</summary>
    private CanvasBitmap? VideoSourceFor(CanvasControl sender) =>
        _isVideo && _videoHasFrame && _videoFrame is { } f && f.Device == sender.Device ? f : null;

    private void Preview_Draw(CanvasControl sender, CanvasDrawEventArgs args)
    {
        if (!_isVideo) { Preview_DrawCore(sender, args); return; }
        lock (_videoLock) Preview_DrawCore(sender, args);   // 画的时候播放器别往这一帧里拷
    }

    private void ShowVideoTabs(bool video)
    {
        ClipTab.Visibility = video ? Visibility.Visible : Visibility.Collapsed;
        RetouchTab.Visibility = video ? Visibility.Collapsed : Visibility.Visible;
        if (video) LiveTab.Visibility = Visibility.Collapsed;
        CompareButton.Visibility = Visibility.Visible;
    }

    /// <summary>关掉视频（打开照片、关编辑器时）。</summary>
    private void CloseVideo()
    {
        _clipGeneration++;
        if (_clipPlayer is { } p)
        {
            _clipPlayer = null;
            p.VideoFrameAvailable -= OnClipFrame;
            try { p.Pause(); p.Source = null; } catch (Exception) { }
            p.Dispose();
        }
        lock (_videoLock)
        {
            _videoFrame?.Dispose();
            _videoFrame = null;
            _videoHasFrame = false;
        }
        TrimStrip.Children.Clear();
        TrimStrip.ColumnDefinitions.Clear();
        _trimDrag = TrimDrag.None;
        _clipEnded = false;
        if (_isVideo)
        {
            _isVideo = false;
            ShowVideoTabs(false);
            if (_mode == Mode.Clip) { Tabs.SelectedItem = AdjustTab; SetMode(Mode.Adjust); }
        }
    }

    // ---------------- 播放 ----------------

    private bool ClipPlaying => _clipPlayer?.PlaybackSession.PlaybackState is MediaPlaybackState.Playing or MediaPlaybackState.Buffering;

    private double ClipPositionMs => _clipPlayer?.PlaybackSession.Position.TotalMilliseconds ?? 0;

    private void ToggleClipPlayback()
    {
        if (_clipPlayer is not { } p) return;
        if (ClipPlaying) p.Pause();
        else
        {
            var (s, e) = VideoTrim.Range(_recipe.Video, _videoMs);
            double pos = ClipPositionMs, frame = 1000 / Math.Max(1, _videoFps);
            if (_clipEnded || pos < s - frame || pos >= e - frame) p.PlaybackSession.Position = TimeSpan.FromMilliseconds(s);
            _clipEnded = false;
            p.Play();
        }
        UpdateClipButton(!ClipPlaying);
    }

    /// <summary>放到剪的结尾：停下（再按播放从剪的开头放）。</summary>
    private void StopAtTrimEnd()
    {
        if (_clipPlayer is not { } p || _trimDrag != TrimDrag.None || !ClipPlaying) return;
        var (_, e) = VideoTrim.Range(_recipe.Video, _videoMs);
        if (ClipPositionMs < e - 1000 / Math.Max(1, _videoFps) / 2) return;
        p.Pause();
        _clipEnded = true;
        UpdateClipButton(false);
    }

    private void UpdateClipButton(bool playing)
    {
        ClipPlayIcon.Glyph = playing ? "" : "";   // 暂停 / 播放
        ToolTipService.SetToolTip(ClipPlayButton, playing ? L("暂停 (空格)") : L("播放 (空格)"));
    }

    private void ClipPlay_Click(object sender, RoutedEventArgs e)
    {
        ToggleClipPlayback();
        Focus(FocusState.Programmatic);
    }

    /// <summary>一帧一帧走（逗号 / 句号）：先停下。</summary>
    private void StepClipFrame(bool forward)
    {
        if (_clipPlayer is not { } p) return;
        if (ClipPlaying) p.Pause();
        if (forward) p.StepForwardOneFrame(); else p.StepBackwardOneFrame();
        UpdateClipButton(false);
    }

    /// <summary>I / O：把开头 / 结尾设在现在的位置。</summary>
    private void SetTrimAtPlayhead(bool start)
    {
        var (s, e) = VideoTrim.Range(_recipe.Video, _videoMs);
        double pos = VideoTrim.SnapToFrame(ClipPositionMs, _videoFps);
        var video = start ? VideoTrim.Set(_recipe.Video, pos, e, _videoMs) : VideoTrim.Set(_recipe.Video, s, pos, _videoMs);
        Apply(null, _recipe with { Video = video });
        SyncClip();
        Changed();
    }

    /// <summary>编辑器的键盘（视频时）：处理了返回 true。</summary>
    private bool HandleVideoKey(Windows.System.VirtualKey key)
    {
        if (!_isVideo) return false;
        switch (key)
        {
            case Windows.System.VirtualKey.Space: ToggleClipPlayback(); return true;
            case (Windows.System.VirtualKey)188: StepClipFrame(false); return true;   // ,
            case (Windows.System.VirtualKey)190: StepClipFrame(true); return true;    // .
            case Windows.System.VirtualKey.I: SetTrimAtPlayhead(true); return true;
            case Windows.System.VirtualKey.O: SetTrimAtPlayhead(false); return true;
            default: return false;
        }
    }

    // ---------------- 去掉声音 ----------------

    private void Mute_Toggled(object sender, RoutedEventArgs e)
    {
        if (_syncing || !_isVideo) return;
        bool on = MuteSwitch.IsOn;
        if (_clipPlayer is { } p) p.IsMuted = on;
        Apply(null, _recipe with { Video = _recipe.Video with { Muted = on } });
        Changed();
    }

    // ---------------- 存这一帧为照片 ----------------

    private async void SaveFrame_Click(object sender, RoutedEventArgs e)
    {
        if (SaveFrameHandler is not { } save || _clipPlayer is null) return;
        if (ClipPlaying) { _clipPlayer.Pause(); UpdateClipButton(false); }
        int ms = (int)Math.Round(ClipPositionMs);
        SaveFrameButton.IsEnabled = false;
        SaveFrameText.Visibility = Visibility.Visible;
        SaveFrameText.Text = L("正在保存…");
        try
        {
            var name = await save(ms, _recipe.Normalized());
            SaveFrameText.Text = L($"已保存为「{name}」，与视频文件放在同一目录。");
        }
        catch (Exception ex)
        {
            SaveFrameText.Text = L($"保存失败：{ex.Message}");
        }
        finally
        {
            SaveFrameButton.IsEnabled = true;
        }
    }

    // ---------------- 胶片条和把手 ----------------

    private async Task LoadTrimStripAsync(string path, int gen)
    {
        TrimLoading.IsActive = true;
        try
        {
            double rs = XamlRoot?.RasterizationScale ?? 1.0;
            int h = (int)Math.Round(64 * rs);
            int w = Math.Max(2, (int)Math.Round(h * (double)_videoPixelW / Math.Max(1, _videoPixelH)));
            int count = VideoTrim.FilmstripCount(_videoMs);
            var times = new TimeSpan[count];
            for (int i = 0; i < count; i++) times[i] = TimeSpan.FromMilliseconds(VideoTrim.FilmstripTime(i, count, _videoMs));
            var frames = await Task.Run(() => VideoFrames.GetFramesAsync(path, times, w, h, CancellationToken.None));
            if (gen != _clipGeneration) { foreach (var f in frames) f.Dispose(); return; }
            for (int i = 0; i < frames.Length; i++)
            {
                TrimStrip.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
                var image = new Image { Stretch = Stretch.UniformToFill };
                Grid.SetColumn(image, i);
                TrimStrip.Children.Add(image);
                var src = new SoftwareBitmapSource();
                using (var f = frames[i]) await src.SetBitmapAsync(f);
                image.Source = src;
            }
        }
        catch (Exception) { /* 没有小图也能剪 */ }
        finally
        {
            if (gen == _clipGeneration) TrimLoading.IsActive = false;
        }
    }

    private double MsToX(double ms) => _videoMs <= 0 ? 0 : Math.Clamp(ms / _videoMs, 0, 1) * TrimHost.ActualWidth;

    private double XToMs(double x) => TrimHost.ActualWidth <= 0 ? 0 : Math.Clamp(x / TrimHost.ActualWidth, 0, 1) * _videoMs;

    /// <summary>把手、暗下去的两头、黄框、播放位置按现在的配方摆好；文字跟着变。</summary>
    private void UpdateTrimLayout()
    {
        if (!_isVideo) return;
        double width = TrimHost.ActualWidth;
        var (s, e) = VideoTrim.Range(_recipe.Video, _videoMs);
        double xs = MsToX(s), xe = MsToX(e);
        const double handle = 14;
        TrimShadeLeft.Width = Math.Max(0, xs);
        TrimShadeRight.Width = Math.Max(0, width - xe);
        TrimStartHandle.Margin = new Thickness(Math.Clamp(xs, 0, Math.Max(0, width - handle)), 0, 0, 0);
        TrimEndHandle.Margin = new Thickness(Math.Clamp(xe - handle, 0, Math.Max(0, width - handle)), 0, 0, 0);
        TrimFrame.Margin = new Thickness(xs, 0, 0, 0);
        TrimFrame.Width = Math.Max(0, xe - xs);
        UpdatePlayhead();
        bool trimmed = _recipe.Video.IsTrimmed;
        TrimText.Text = trimmed
            ? L($"开始 {Clock(s)}  ·  结束 {Clock(e)}  ·  剪辑后 {Clock(e - s)}（原时长 {Clock(_videoMs)}）")
            : L($"全长 {Clock(_videoMs)}，未剪辑");
    }

    private void UpdatePlayhead()
    {
        if (!_isVideo) return;
        double pos = ClipPositionMs;
        TrimPlayhead.Margin = new Thickness(Math.Max(0, MsToX(pos) - 1.5), -4, 0, -4);
        var (s, e) = VideoTrim.Range(_recipe.Video, _videoMs);
        ClipTimeText.Text = $"{Clock(Math.Clamp(pos, s, e) - s)} / {Clock(e - s)}";
    }

    /// <summary>「0:12.3」「1:02:03.4」</summary>
    private static string Clock(double ms)
    {
        var t = TimeSpan.FromMilliseconds(Math.Max(0, ms));
        string tenth = $"{t.Milliseconds / 100}";
        return t.TotalHours >= 1 ? $"{(int)t.TotalHours}:{t.Minutes:00}:{t.Seconds:00}.{tenth}" : $"{t.Minutes}:{t.Seconds:00}.{tenth}";
    }

    /// <summary>撤销、复原以后：开关和把手跟着配方走。</summary>
    private void SyncClip()
    {
        if (!_isVideo) return;
        bool was = _syncing;
        _syncing = true;
        try { MuteSwitch.IsOn = _recipe.Video.Muted; }
        finally { _syncing = was; }
        if (_clipPlayer is { } p) p.IsMuted = _recipe.Video.Muted;
        UpdateTrimLayout();
    }

    private void TrimHost_SizeChanged(object sender, SizeChangedEventArgs e) => UpdateTrimLayout();

    private void TrimHost_PointerPressed(object sender, PointerRoutedEventArgs e)
    {
        if (!_isVideo || _clipPlayer is null || _videoMs <= 0) return;
        double x = e.GetCurrentPoint(TrimHost).Position.X;
        var (s, en) = VideoTrim.Range(_recipe.Video, _videoMs);
        double ds = Math.Abs(x - (MsToX(s) + 7)), de = Math.Abs(x - (MsToX(en) - 7));
        _trimDrag = Math.Min(ds, de) <= 16 ? (ds <= de ? TrimDrag.Start : TrimDrag.End) : TrimDrag.Playhead;
        _wasPlayingBeforeDrag = ClipPlaying;
        if (ClipPlaying) _clipPlayer.Pause();
        _trimBefore = _recipe;
        TrimHost.CapturePointer(e.Pointer);
        MoveTrim(x);
        e.Handled = true;
    }

    private void TrimHost_PointerMoved(object sender, PointerRoutedEventArgs e)
    {
        if (_trimDrag == TrimDrag.None) return;
        MoveTrim(e.GetCurrentPoint(TrimHost).Position.X);
        e.Handled = true;
    }

    /// <summary>拖到 <paramref name="x"/>：把手改剪的地方（配方先直接改，松手时记一步），画面跳到那一帧。</summary>
    private void MoveTrim(double x)
    {
        if (_clipPlayer is not { } p) return;
        double ms = VideoTrim.SnapToFrame(XToMs(x), _videoFps);
        var (s, e) = VideoTrim.Range(_recipe.Video, _videoMs);
        double seek = ms;
        if (_trimDrag == TrimDrag.Start)
        {
            _recipe = _recipe with { Video = VideoTrim.Set(_recipe.Video, ms, e, _videoMs) };
            seek = VideoTrim.Range(_recipe.Video, _videoMs).Start;
        }
        else if (_trimDrag == TrimDrag.End)
        {
            _recipe = _recipe with { Video = VideoTrim.Set(_recipe.Video, s, ms, _videoMs) };
            seek = Math.Max(0, VideoTrim.Range(_recipe.Video, _videoMs).End - 1000 / Math.Max(1, _videoFps));
        }
        p.PlaybackSession.Position = TimeSpan.FromMilliseconds(seek);
        _clipEnded = false;
        UpdateTrimLayout();
    }

    private void TrimHost_PointerReleased(object sender, PointerRoutedEventArgs e)
    {
        if (_trimDrag == TrimDrag.None) return;
        var drag = _trimDrag;
        _trimDrag = TrimDrag.None;
        TrimHost.ReleasePointerCaptures();
        if (_trimBefore is { } before && before != _recipe)
        {
            PushHistory(before, null);
            UpdateHistoryButtons();
            Changed();
        }
        _trimBefore = null;
        if (_clipPlayer is not { } p) return;
        if (drag != TrimDrag.Playhead)
        {
            // 松手后从剪的开头接着放
            p.PlaybackSession.Position = TimeSpan.FromMilliseconds(VideoTrim.Range(_recipe.Video, _videoMs).Start);
            p.Play();
            UpdateClipButton(true);
        }
        else if (_wasPlayingBeforeDrag) { p.Play(); UpdateClipButton(true); }
        UpdateTrimLayout();
    }
}
