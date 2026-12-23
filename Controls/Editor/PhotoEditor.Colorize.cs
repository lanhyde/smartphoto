using System;
using System.IO;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Controls.Primitives;
using Microsoft.UI.Xaml.Media.Imaging;
using SmartPhoto.Core.Colorizing;
using SmartPhoto.Core.Editing;
using SmartPhoto.Core.Faces;
using SmartPhoto.Imaging;
using Windows.Graphics.Imaging;

namespace SmartPhoto.Controls.Editor;

/// <summary>
/// 「调整」页最上面的自动上色（docs/design/colorize.md 第 2 节）：
///   · 颜色图（<see cref="_colorMap"/>）是模型对修补过的照片猜的颜色，修补或模型变了才重算；
///   · 预览用的 <see cref="_colorized"/> = 修补过的预览图按样子和强度上色，换样子、拖强度只重做这一步（不跑模型）；
///   · 打开时看一眼是不是黑白 / 泛黄（满是文字的不提示），是就在顶上提示。
/// </summary>
public sealed partial class PhotoEditor
{
    private ColorMap? _colorMap;
    private (RetouchSettings Retouch, string? Model, int V)? _colorMapFor;
    private SourceSlot? _colorized;
    private (ColorizeSettings Colorize, RetouchSettings Retouch)? _colorizedFor;
    private bool _colorizeBusy, _colorizeMissing, _openedWithColorize, _looksFor;
    private string? _colorizeError;
    private PhotoTint _tint;
    private int _textLength;

    /// <summary>配方里的上色（选了视频帧、长曝光时不上色）。</summary>
    private ColorizeSettings WantedColorize => _recipe.UsesLiveVideo ? ColorizeSettings.None : _recipe.Colorize;

    private void ResetColorize(int textLength)
    {
        DisposeColorize();
        _textLength = textLength;
        _tint = PhotoTint.Color;
        _colorizeError = null;
        _colorizeMissing = false;
        _openedWithColorize = !_recipe.Colorize.IsIdentity;
    }

    private void DisposeColorize()
    {
        _colorized?.Dispose();
        _colorized = null;
        _colorizedFor = null;
        _colorMap = null;
        _colorMapFor = null;
        _looksFor = false;
        LookNaturalImage.Source = LookVintageImage.Source = LookVividImage.Source = null;
    }

    /// <summary>打开照片后：看看是不是黑白 / 泛黄（只看预览图，不进数据库）。</summary>
    private async void AnalyzeTint(SourceSlot still)
    {
        try
        {
            var img = await Task.Run(() => RetouchService.ToImage(still.Pixels));
            var tint = await Task.Run(() => GrayscaleDetector.Analyze(img).Tint);
            if (!ReferenceEquals(still, _still)) return;
            _tint = tint;
            UpdateColorizeUi();
        }
        catch (Exception ex) when (ex is ObjectDisposedException or InvalidOperationException) { }
        catch (Exception ex) { App.LogCrash("黑白判断", ex); }
    }

    /// <summary>上色的源图：有修补而且补好了用补过的，否则原照片。</summary>
    private SourceSlot? ColorizeBase => !WantedRetouch.IsIdentity && _retouched is not null ? _retouched : _still;

    /// <summary>配方的上色（或者修补）变了：后台算颜色图、上色，好了换预览。</summary>
    private async void EnsureColorize()
    {
        try
        {
            if (_isVideo || _still is null || _photoPath is not { } path || _photoW == 0) { UpdateColorizeUi(); return; }
            var want = WantedColorize;
            if (want.IsIdentity)
            {
                if (_colorized is not null) { _colorized.Dispose(); _colorized = null; Preview.Invalidate(); }
                _colorizedFor = null;
                _colorizeMissing = false;
                _colorizeError = null;
                UpdateColorizeUi();
                return;
            }
            // 修补还没补好：补好以后会再叫这里
            if (_retouchBusy || !WantedRetouch.Equals(_retouchedFor)) { UpdateColorizeUi(); return; }
            var state = (want, _retouchedFor);
            if (_colorizedFor is { } done && done.Equals(state)) { UpdateColorizeUi(); return; }
            if (_colorizeBusy) return;   // 做完会再看一次
            if (ColorizeBase is not { } baseSlot) return;

            _colorizeBusy = true;
            _colorizeError = null;
            UpdateColorizeUi();
            var token = _loadCts?.Token ?? CancellationToken.None;
            var pixels = SoftwareBitmap.Copy(baseSlot.Pixels);
            uint w = _photoW, h = _photoH;
            SoftwareBitmap? result = null;
            try
            {
                var mapFor = (_retouchedFor, want.Model, want.V);
                if (_colorMap is null || _colorMapFor is not { } mf || !mf.Equals(mapFor))
                {
                    var recipe = _recipe with { Retouch = _retouchedFor, Colorize = want };
                    _colorMap = await Task.Run(() => ColorizeService.GetMapAsync(pixels, w, h, s => DecodePhotoAsync(path, s, token), path, recipe, token));
                    _colorMapFor = _colorMap is null ? null : mapFor;
                    _looksFor = false;
                }
                if (token.IsCancellationRequested) return;
                if (_colorMap is not { } map)
                {
                    _colorizeMissing = !ColorizeService.ModelInstalled;
                    if (!_colorizeMissing) _colorizeError = L("上色失败，详情请参阅 crash.log。");
                    _colorized?.Dispose();
                    _colorized = null;
                }
                else
                {
                    _colorizeMissing = false;
                    var img = RetouchService.ToImage(pixels);
                    await Task.Run(() => ColorizeEngine.Apply(img, map, want), token);
                    result = RetouchService.ToBitmap(img);
                    if (token.IsCancellationRequested || _still is null) return;
                    _colorized?.Dispose();
                    _colorized = new SourceSlot(-1, result);
                    _colorized.Upload(Preview.Device);
                    result = null;
                    if (!_looksFor) { _looksFor = true; _ = RenderLooksAsync(pixels, map); pixels = null; }
                }
                _colorizedFor = state;
                if (_mode == Mode.Filter) RefreshFilterPreviews();
            }
            catch (OperationCanceledException) { }
            catch (Exception ex)
            {
                App.LogCrash("上色", ex);
                _colorizeError = L($"上色失败：{ex.Message}");
                _colorizedFor = state;   // 不要一直重试
            }
            finally
            {
                pixels?.Dispose();
                result?.Dispose();
                _colorizeBusy = false;
            }
            UpdateColorizeUi();
            Preview.Invalidate();
            if (!token.IsCancellationRequested) EnsureColorize();
        }
        catch (Exception ex) { App.LogCrash("上色", ex); }
    }

    /// <summary>三种样子的小图：源图缩到 120 像素高，各上一遍色。</summary>
    private async Task RenderLooksAsync(SoftwareBitmap pixels, ColorMap map)
    {
        try
        {
            var small = await Task.Run(() =>
            {
                var img = RetouchService.ToImage(pixels);
                return Shrink(img, 120);
            });
            foreach (var (look, image) in new[] { (ColorizeLook.Natural, LookNaturalImage), (ColorizeLook.Vintage, LookVintageImage), (ColorizeLook.Vivid, LookVividImage) })
            {
                var copy = new BgraImage((byte[])small.Pixels.Clone(), small.Width, small.Height);
                await Task.Run(() => ColorizeEngine.Apply(copy, map, look, 1));
                var src = new SoftwareBitmapSource();
                await src.SetBitmapAsync(RetouchService.ToBitmap(copy));
                if (!ReferenceEquals(map, _colorMap)) return;
                image.Source = src;
            }
        }
        catch (Exception ex) { App.LogCrash("上色小图", ex); }
        finally { pixels.Dispose(); }
    }

    /// <summary>按面积平均缩到 <paramref name="height"/> 像素高（小图用）。</summary>
    private static BgraImage Shrink(BgraImage img, int height)
    {
        if (img.Height <= height) return img;
        int h = height, w = Math.Max(1, (int)Math.Round((double)img.Width * h / img.Height));
        var p = new byte[w * h * 4];
        double kx = (double)img.Width / w, ky = (double)img.Height / h;
        for (int y = 0; y < h; y++)
            for (int x = 0; x < w; x++)
            {
                int x0 = (int)(x * kx), x1 = Math.Max(x0 + 1, (int)((x + 1) * kx)), y0 = (int)(y * ky), y1 = Math.Max(y0 + 1, (int)((y + 1) * ky));
                long b = 0, g = 0, r = 0, n = 0;
                for (int yy = y0; yy < y1; yy++)
                    for (int xx = x0; xx < x1; xx++)
                    {
                        int o = (yy * img.Width + xx) * 4;
                        b += img.Pixels[o]; g += img.Pixels[o + 1]; r += img.Pixels[o + 2]; n++;
                    }
                int d = (y * w + x) * 4;
                p[d] = (byte)(b / n); p[d + 1] = (byte)(g / n); p[d + 2] = (byte)(r / n); p[d + 3] = 255;
            }
        return new BgraImage(p, w, h);
    }

    /// <summary>上色区的按钮、样子、强度、提示。</summary>
    private void UpdateColorizeUi()
    {
        if (ColorizeSection is null) return;
        ColorizeSection.Visibility = _isVideo ? Visibility.Collapsed : Visibility.Visible;
        if (_isVideo) return;
        var c = _recipe.Colorize;
        bool on = !c.IsIdentity;
        bool liveVideo = _recipe.UsesLiveVideo;

        ColorizeHint.Visibility = !on && !liveVideo && GrayscaleDetector.ShouldSuggest(_tint, _textLength) ? Visibility.Visible : Visibility.Collapsed;
        ColorizeButton.Visibility = on ? Visibility.Collapsed : Visibility.Visible;
        ColorizeButton.IsEnabled = !liveVideo && _still is not null;
        ColorizeOptions.Visibility = on ? Visibility.Visible : Visibility.Collapsed;
        bool pending = _colorizeBusy || (on && !liveVideo && (_colorizedFor is not { } d || !d.Equals((WantedColorize, _retouchedFor))));
        ColorizeRing.IsActive = pending;
        ColorizeRing.Visibility = pending || !on ? Visibility.Visible : Visibility.Collapsed;

        _syncing = true;
        try
        {
            var look = c.LookKind;
            LookNatural.IsChecked = on && look == ColorizeLook.Natural;
            LookVintage.IsChecked = on && look == ColorizeLook.Vintage;
            LookVivid.IsChecked = on && look == ColorizeLook.Vivid;
            ColorizeStrength.Value = Math.Round(c.Strength * 100);
            ColorizeStrengthText.Text = $"{ColorizeStrength.Value:0}";
        }
        finally { _syncing = false; }

        string? status = null;
        if (liveVideo && on) status = _recipe.LiveEffect == LiveEffect.LongExposure
            ? L("已选择长曝光：上色仅适用于原照片，请先在「实况」页切换回其他效果。")
            : L("已选择视频中的一帧作为主照片：上色仅适用于原照片，请先在「实况」页切换回原照片。");
        else if (_colorizeError is not null) status = _colorizeError;
        else if (on && _colorizeMissing)
            status = _openedWithColorize
                ? L("需下载上色模型才能显示此照片的上色效果（设置 › 搜索 › 上色模型）。")
                : L($"需要先下载上色模型（约 {ColorizeModelPackage.TotalBytes / 1_000_000} MB）：设置 › 搜索 › 上色模型。");
        else if (on && pending) status = ColorizeService.ModelInstalled ? L("正在上色…（首次需加载模型，耗时稍长）") : null;
        ColorizeStatusText.Text = status ?? "";
        ColorizeStatusText.Visibility = status is null ? Visibility.Collapsed : Visibility.Visible;
    }

    private void Colorize_Click(object sender, RoutedEventArgs e)
    {
        if (_recipe.UsesLiveVideo) return;
        if (!ColorizeService.ModelInstalled)
        {
            // 没有模型：不改配方，只说要先下载
            _colorizeMissing = true;
            ColorizeStatusText.Text = L($"需要先下载上色模型（约 {ColorizeModelPackage.TotalBytes / 1_000_000} MB）：设置 › 搜索 › 上色模型。照片不会上传。");
            ColorizeStatusText.Visibility = Visibility.Visible;
            return;
        }
        Apply(null, _recipe with { Colorize = ColorizeModelIds.Default });
        Changed();
    }

    private void ColorizeLook_Click(object sender, RoutedEventArgs e)
    {
        if (_syncing || sender is not ToggleButton { Tag: string look } || _recipe.Colorize.IsIdentity) { UpdateColorizeUi(); return; }
        Apply("colorize-look", _recipe with { Colorize = _recipe.Colorize with { Look = look } });
        Changed();
    }

    private void ColorizeStrength_ValueChanged(object sender, RangeBaseValueChangedEventArgs e)
    {
        if (ColorizeStrengthText is null) return;
        ColorizeStrengthText.Text = $"{e.NewValue:0}";
        if (_syncing || _recipe.Colorize.IsIdentity) return;
        Apply("colorize-strength", _recipe with { Colorize = _recipe.Colorize with { Strength = e.NewValue / 100 } });
        Changed();
    }

    private void ColorizeRemove_Click(object sender, RoutedEventArgs e)
    {
        if (_recipe.Colorize.IsIdentity) return;
        Apply(null, _recipe with { Colorize = ColorizeSettings.None });
        Changed();
    }

    private void OnColorizeModelChanged() => DispatcherQueue.TryEnqueue(() =>
    {
        if (!IsOpen) return;
        // 模型下载完 / 删了：重算
        _colorMap = null;
        _colorMapFor = null;
        _colorizedFor = null;
        _colorizeMissing = false;
        EnsureColorize();
    });
}
