using System;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Input;
using Microsoft.UI.Xaml.Media;
using Microsoft.UI.Xaml.Media.Imaging;
using SmartPhoto.Core.Editing;
using SmartPhoto.Core.Live;
using SmartPhoto.Imaging;
using Windows.Media.Core;
using Windows.Media.Playback;
using Windows.Storage;

namespace SmartPhoto.Controls.Editor;

/// <summary>
/// 「实况」页上面的四个效果按钮（docs/design/live-effects.md 第 9 节）：实况 / 循环 / 来回 / 长曝光。
///   · 每个按钮是这张的小预览：实况是原照片，循环、来回是视频中间那一帧（悬停时在按钮里放做好的小视频），长曝光是叠好的图；
///   · 选了循环、来回：预览上放做好的小视频（套了编辑）；选了长曝光：预览的源图换成叠好的图，照常调色、裁剪；
///   · 视频太短、对不齐、首尾接不上、长曝光的尺寸写在按钮下面。
/// 只改配方（<see cref="EditRecipe.LiveEffect"/>），能撤销、复原。效果文件在 <see cref="LiveEffectCache"/> 里做、存。
/// </summary>
public sealed partial class PhotoEditor
{
    private LiveAnalysis? _analysis;
    private bool _analysisFailed;
    private bool _effectsEntered;
    private SourceSlot? _longExposure;       // 长曝光的源图（预览大小），Ms = -2
    private MediaPlayer? _effectPlayer;      // 预览上放循环、来回
    private MediaPlayer? _effectHoverPlayer; // 按钮里悬停放
    private string? _effectClipShown;        // 预览上正在放的小视频
    private int _effectVideoToken;

    private static readonly SolidColorBrush s_selectedBorder = new(Windows.UI.Color.FromArgb(255, 0x4C, 0xA3, 0xF0));
    private static readonly SolidColorBrush s_plainBorder = new(Windows.UI.Color.FromArgb(0, 0, 0, 0));

    /// <summary>换照片、关闭：清掉上一张的效果状态（<see cref="ResetLive"/> 里调用）。</summary>
    private void ResetEffects()
    {
        _analysis = null;
        _analysisFailed = false;
        _effectsEntered = false;
        _longExposure?.Dispose();
        _longExposure = null;
        StopEffectVideo();
        StopHoverVideo();
        if (_effectPlayer is not null) _effectPlayer.Source = null;
        if (_effectHoverPlayer is not null) _effectHoverPlayer.Source = null;
        EffectLiveImage.Source = EffectLoopImage.Source = EffectBounceImage.Source = EffectLongExposureImage.Source = null;
        EffectLongExposureRing.IsActive = false;
        EffectNoteText.Text = "";
    }

    /// <summary>进了「实况」页：按钮的小预览、分析视频（能不能循环、对不对得齐）、长曝光的小图。</summary>
    private async void EnterEffects(int gen)
    {
        UpdateEffectUi();
        RefreshEffectVideo();
        if (_effectsEntered || _livePath is not { } path) return;
        _effectsEntered = true;

        // 实况：原照片；循环、来回：视频中间那一帧
        if (_still is { } still)
        {
            var src = new SoftwareBitmapSource();
            await src.SetBitmapAsync(Windows.Graphics.Imaging.SoftwareBitmap.Copy(still.Pixels));
            if (gen != _liveGeneration) return;
            EffectLiveImage.Source = src;
        }
        try
        {
            double rs = XamlRoot?.RasterizationScale ?? 1.0;
            int h = (int)Math.Round(72 * rs);
            int w = Math.Max(2, (int)Math.Round(h * (double)_videoW / Math.Max(1, _videoH)));
            using var mid = await Task.Run(() => VideoFrames.GetFrameAsync(path, (int)(_videoDuration.TotalMilliseconds / 2), w, h, CancellationToken.None));
            if (gen != _liveGeneration) return;
            var a = new SoftwareBitmapSource();
            await a.SetBitmapAsync(mid);
            var b = new SoftwareBitmapSource();
            await b.SetBitmapAsync(mid);
            if (gen != _liveGeneration) return;
            EffectLoopImage.Source = a;
            EffectBounceImage.Source = b;
        }
        catch (Exception) { /* 没有小图也能选 */ }

        // 分析（约 1 秒）：哪些效果能用
        var analysis = await LiveEffectCache.AnalyzeAsync(path, CancellationToken.None);
        if (gen != _liveGeneration) return;
        _analysis = analysis;
        _analysisFailed = analysis is null;
        UpdateEffectUi();

        // 长曝光的小图（叠一次存下来，以后选长曝光时直接用）
        if (analysis?.IsAvailable(LiveEffect.LongExposure) == true) await LoadLongExposureThumbAsync(gen);
    }

    private async Task LoadLongExposureThumbAsync(int gen)
    {
        if (_livePath is not { } path) return;
        EffectLongExposureRing.IsActive = true;
        try
        {
            var png = await LiveEffectCache.LongExposureAsync(path, CancellationToken.None);
            if (png is null || gen != _liveGeneration) return;
            var bmp = new BitmapImage { DecodePixelHeight = (int)Math.Round(72 * (XamlRoot?.RasterizationScale ?? 1.0)) };
            bmp.UriSource = new Uri(png);
            EffectLongExposureImage.Source = bmp;
        }
        catch (Exception) { }
        finally
        {
            if (gen == _liveGeneration) EffectLongExposureRing.IsActive = false;
        }
    }

    // ---------------- 选效果 ----------------

    private async void Effect_Click(object sender, RoutedEventArgs e)
    {
        if (sender is not Button { Tag: string tag } || !Enum.TryParse<LiveEffect>(tag, out var effect)) return;
        if (effect == _recipe.LiveEffect) return;
        var next = _recipe with { LiveEffect = effect };
        if (effect == LiveEffect.LongExposure)
        {
            // 修补是在原照片上做的：长曝光用不上（和换主照片一样先确认）
            if (!await ConfirmDropRetouchAsync(longExposure: true)) return;
            next = next with { Retouch = RetouchSettings.None };
        }
        _frameTimer?.Stop();
        _frameCts?.Cancel();
        _candidate?.Dispose();
        _candidate = null;
        ScrubVideo.Visibility = Visibility.Collapsed;
        Apply(null, next);
        Changed();
        UpdateLiveStatus();
        await EnsureLongExposureLoadedAsync();
        RefreshEffectVideo();
    }

    /// <summary>配方是长曝光、还没有长曝光的源图：做（或者从缓存读）出来，取到之前先显示原照片。</summary>
    private async Task EnsureLongExposureLoadedAsync()
    {
        if (_recipe.LiveEffect != LiveEffect.LongExposure || _longExposure is not null || _livePath is not { } path) return;
        int gen = _liveGeneration;
        LoadingRing.IsActive = true;
        try
        {
            var png = await LiveEffectCache.LongExposureAsync(path, CancellationToken.None);
            if (gen != _liveGeneration) return;
            if (png is null)
            {
                EffectNoteText.Text = L("无法读取此视频，无法生成长曝光：仍显示原照片。");
                return;
            }
            double side = _liveMaxSide;
            var (bmp, _, _) = await Task.Run(() => WicDecoding.DecodeToFitAsync(png, side, side, PreviewMaxPixels, CancellationToken.None));
            if (gen != _liveGeneration || _longExposure is not null) { bmp.Dispose(); return; }
            _longExposure = new SourceSlot(-2, bmp);
            _longExposure.Upload(Preview.Device);
            if (EffectLongExposureImage.Source is null) _ = LoadLongExposureThumbAsync(gen);
            Preview.Invalidate();
        }
        catch (Exception ex)
        {
            if (gen == _liveGeneration) EffectNoteText.Text = L($"无法打开长曝光：{ex.Message}");
        }
        finally
        {
            if (gen == _liveGeneration) LoadingRing.IsActive = false;
        }
    }

    // ---------------- 预览上放循环、来回 ----------------

    /// <summary>在「实况」页、选了循环或来回：预览上放做好的小视频（套了现在的编辑）；否则停掉。</summary>
    private async void RefreshEffectVideo()
    {
        int token = ++_effectVideoToken;
        if (_mode != Mode.Live || _livePath is not { } path || _recipe.LiveEffect is not (LiveEffect.Loop or LiveEffect.Bounce))
        {
            StopEffectVideo();
            return;
        }
        var recipe = _recipe;
        LoadingRing.IsActive = true;
        string? clip;
        try { clip = await LiveEffectCache.ClipAsync(path, recipe, CancellationToken.None); }
        catch (Exception) { clip = null; }
        if (token != _effectVideoToken) return;
        LoadingRing.IsActive = false;
        if (clip is null)
        {
            StopEffectVideo();
            EffectNoteText.Text = L("此视频无法使用该效果（无法读取或时长过短）。");
            return;
        }
        if (_effectPlayer is null)
        {
            _effectPlayer = new MediaPlayer { AutoPlay = false, IsMuted = true, IsLoopingEnabled = true };
            _effectPlayer.CommandManager.IsEnabled = false;
            EffectVideo.SetMediaPlayer(_effectPlayer);
        }
        if (_effectClipShown != clip)
        {
            try
            {
                var file = await StorageFile.GetFileFromPathAsync(clip);
                if (token != _effectVideoToken) return;
                _effectPlayer.Source = MediaSource.CreateFromStorageFile(file);
                _effectClipShown = clip;
            }
            catch (Exception) { StopEffectVideo(); return; }
        }
        EffectVideo.Visibility = Visibility.Visible;
        _effectPlayer.Play();
    }

    private void StopEffectVideo()
    {
        _effectPlayer?.Pause();
        EffectVideo.Visibility = Visibility.Collapsed;
    }

    // ---------------- 按钮里悬停放 ----------------

    private async void EffectButton_PointerEntered(object sender, PointerRoutedEventArgs e)
    {
        if (sender is not Button { Tag: string tag } button || !button.IsEnabled || _livePath is not { } path) return;
        if (!Enum.TryParse<LiveEffect>(tag, out var effect)) return;
        var element = effect == LiveEffect.Loop ? EffectLoopVideo : EffectBounceVideo;
        int gen = _liveGeneration;
        string? clip;
        try { clip = await LiveEffectCache.ClipAsync(path, _recipe with { LiveEffect = effect }, CancellationToken.None); }
        catch (Exception) { return; }
        if (clip is null || gen != _liveGeneration || !button.IsPointerOver) return;
        if (_effectHoverPlayer is null)
        {
            _effectHoverPlayer = new MediaPlayer { AutoPlay = false, IsMuted = true, IsLoopingEnabled = true };
            _effectHoverPlayer.CommandManager.IsEnabled = false;
        }
        StopHoverVideo();
        try
        {
            var file = await StorageFile.GetFileFromPathAsync(clip);
            if (!button.IsPointerOver) return;
            _effectHoverPlayer.Source = MediaSource.CreateFromStorageFile(file);
        }
        catch (Exception) { return; }
        element.SetMediaPlayer(_effectHoverPlayer);
        element.Visibility = Visibility.Visible;
        _effectHoverPlayer.Play();
    }

    private void EffectButton_PointerExited(object sender, PointerRoutedEventArgs e) => StopHoverVideo();

    private void StopHoverVideo()
    {
        _effectHoverPlayer?.Pause();
        EffectLoopVideo.Visibility = Visibility.Collapsed;
        EffectBounceVideo.Visibility = Visibility.Collapsed;
    }

    // ---------------- 显示 ----------------

    /// <summary>按钮选中的样子、能不能点、下面的说明；长曝光时主照片那一块变灰。</summary>
    private void UpdateEffectUi()
    {
        if (_livePath is null) return;
        var effect = _recipe.LiveEffect;
        foreach (var (button, e) in new[] { (EffectLiveButton, LiveEffect.Live), (EffectLoopButton, LiveEffect.Loop),
                     (EffectBounceButton, LiveEffect.Bounce), (EffectLongExposureButton, LiveEffect.LongExposure) })
        {
            button.BorderBrush = e == effect ? s_selectedBorder : s_plainBorder;
            // 循环、长曝光要等分析完才知道能不能做；选着的一直能点（不然换不回来）
            button.IsEnabled = e == effect || e is LiveEffect.Live or LiveEffect.Bounce || _analysis?.IsAvailable(e) == true;
        }

        var a = _analysis;
        string note;
        if (a is null) note = _analysisFailed ? L("无法读取视频：无法使用循环、长曝光。") : L("正在分析视频…");
        else if (!a.IsAvailable(LiveEffect.LongExposure)) note = L("视频过短：仅可选择实况和来回。");
        else note = effect switch
        {
            LiveEffect.LongExposure => L($"长曝光：将视频的每一帧叠加为一张照片，{a.Width} × {a.Height}（视频尺寸，小于原照片）。"),
            LiveEffect.Loop when a.Loop is { PoorSeam: true } => L("此照片首尾衔接不够自然，循环回到开头时可能察觉。"),
            LiveEffect.Loop or LiveEffect.Bounce => L("在大图中打开时静音循环播放；网格和导出的照片仍为主照片。"),
            _ => L("选择一种效果：循环、来回在大图中持续播放；长曝光将整段视频叠加为一张照片。"),
        };
        if (a is { Alignment.Failed: true } && effect != LiveEffect.Live) note += L(" 此照片无法对齐（抖动过大），未进行防抖处理。");
        EffectNoteText.Text = note;

        bool longExposure = effect == LiveEffect.LongExposure;
        KeyFrameOffText.Visibility = longExposure ? Visibility.Visible : Visibility.Collapsed;
        KeyFrameSection.Opacity = longExposure ? 0.4 : 1;
        KeyFrameSection.IsHitTestVisible = !longExposure;
    }
}
