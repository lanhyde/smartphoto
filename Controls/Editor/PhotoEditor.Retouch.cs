using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Numerics;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.Graphics.Canvas;
using Microsoft.Graphics.Canvas.Geometry;
using Microsoft.UI.Input;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Controls.Primitives;
using Microsoft.UI.Xaml.Input;
using SmartPhoto.Core.Editing;
using SmartPhoto.Core.Retouching;
using SmartPhoto.Imaging;
using Windows.Foundation;
using Windows.Graphics.Imaging;
using Windows.UI;

namespace SmartPhoto.Controls.Editor;

/// <summary>
/// 「修补」页（docs/design/retouch.md 第 2 节）：在预览上涂一笔，松开就补上。
///   · 预览显示整个框（不裁剪，和裁剪页一样）；屏幕上的点按几何变换的逆变换换算成原图（转正后）上的 0..1 坐标；
///   · 补好的原照片 = <see cref="_retouched"/>（原照片按屏幕大小解码后贴上补丁），预览、滤镜小样都用它；
///   · 补的时候这一笔的红色留着、上面一个小转圈，补好了换成新画面。同一时间只补一次，补完发现配方又变了就接着补。
/// </summary>
public sealed partial class PhotoEditor
{
    private const int ManyStrokes = 200;

    private string? _photoPath;
    private uint _photoW, _photoH;          // 原照片转正后的原分辨率
    private SourceSlot? _retouched;         // 原照片贴上补丁（_retouchedFor 那几笔）
    private RetouchSettings _retouchedFor = RetouchSettings.None;
    private bool _retouchBusy;
    private string? _retouchError;
    private static bool s_largeHintShown;   // 「涂了大块、没有模型」的提示这次运行只出一次
    private bool _largeHintNow;

    // 正在涂的一笔（原图上的 0..1 坐标）和屏幕上的位置
    private List<double>? _paint;
    private Point _lastPaintScreen;
    private Point? _hover;
    private Matrix3x2 _srcToScreen, _screenToSrc;   // 预览：源图像素 ↔ 控件坐标（每次画的时候更新）
    private double _srcW, _srcH;

    private double BrushRadius => BrushSlider.Value / 100;

    private void ResetRetouch(string path)
    {
        _photoPath = path;
        _photoW = _photoH = 0;
        _retouched?.Dispose();
        _retouched = null;
        _retouchedFor = RetouchSettings.None;
        _retouchError = null;
        _largeHintNow = false;
        _paint = null;
        _hover = null;
        ResetPick();
    }

    private void DisposeRetouch()
    {
        _retouched?.Dispose();
        _retouched = null;
        _retouchedFor = RetouchSettings.None;
        _paint = null;
        ResetPick();
    }

    /// <summary>配方里的修补（选了视频帧时不补）。</summary>
    private RetouchSettings WantedRetouch => _recipe.UsesLiveVideo ? RetouchSettings.None : _recipe.Retouch;

    /// <summary>预览用的原照片：有修补而且补过了用补过的（补新的一笔时先显示补到上一笔的）。</summary>
    /// <summary>上色了而且上好了用上过色的（它本身就是在补过的图上上的色）。</summary>
    private SourceSlot? StillForPreview =>
        !WantedColorize.IsIdentity && _colorized is not null ? _colorized
        : !WantedRetouch.IsIdentity && _retouched is not null ? _retouched : _still;

    /// <summary>配方的修补变了（涂了一笔、撤销、复原）：在后台补，补好了换预览。</summary>
    private async void EnsureRetouch()
    {
        try
        {
            if (_still is not { } still || _photoPath is not { } path || _photoW == 0) return;
            var want = WantedRetouch;
            if (want.Equals(_retouchedFor)) { UpdateRetouchUi(); return; }
            if (want.IsIdentity)
            {
                _retouched?.Dispose();
                _retouched = null;
                _retouchedFor = RetouchSettings.None;
                UpdateRetouchUi();
                Preview.Invalidate();
                EnsureColorize();
                return;
            }
            if (_retouchBusy) return;   // 补完以后会再看一次
            _retouchBusy = true;
            _retouchError = null;
            UpdateRetouchUi();
            var token = _loadCts?.Token ?? CancellationToken.None;
            // 拷一份：后台补的时候关掉编辑器会释放原来那张
            var pixels = SoftwareBitmap.Copy(still.Pixels);
            uint w = _photoW, h = _photoH;
            SoftwareBitmap? result = null;
            try
            {
                result = await Task.Run(() => RetouchService.ApplyAsync(pixels, w, h, s => DecodePhotoAsync(path, s, token), path, want, token));
                if (ReferenceEquals(result, pixels)) result = null;   // 照片读不了：不补
                if (token.IsCancellationRequested || !ReferenceEquals(still, _still)) return;
                _retouched?.Dispose();
                _retouched = result is null ? null : new SourceSlot(-1, result);
                _retouched?.Upload(Preview.Device);
                result = null;
                _retouchedFor = want;
                if (want.Strokes.Count > 0 && !RetouchService.ModelInstalled && RetouchMask.IsLarge(want.Strokes[^1], (int)w, (int)h)
                    && !s_largeHintShown && !want.Strokes[^1].IsModel)
                {
                    s_largeHintShown = true;
                    _largeHintNow = true;
                }
                if (_mode == Mode.Filter) RefreshFilterPreviews();
            }
            catch (OperationCanceledException) { }
            catch (Exception ex)
            {
                App.LogCrash("修补", ex);
                _retouchError = L($"此笔修补失败：{ex.Message}");
                _retouchedFor = want;   // 不要一直重试；再涂一笔或撤销时再补
            }
            finally
            {
                pixels.Dispose();
                result?.Dispose();
                _retouchBusy = false;
            }
            UpdateRetouchUi();
            Preview.Invalidate();
            if (!token.IsCancellationRequested) { EnsureRetouch(); EnsureColorize(); }
        }
        catch (Exception ex) { App.LogCrash("修补", ex); }
    }

    private static async Task<SoftwareBitmap> DecodePhotoAsync(string path, double scale, CancellationToken ct)
    {
        var bytes = await File.ReadAllBytesAsync(path, ct).ConfigureAwait(false);
        var decoder = await WicDecoding.OpenAsync(bytes, ct).ConfigureAwait(false);
        return await WicDecoding.DecodeScaledAsync(decoder, scale, ct).ConfigureAwait(false);
    }

    /// <summary>修补页右边的说明、状态、提示。</summary>
    private void UpdateRetouchUi()
    {
        var want = WantedRetouch;
        bool keyFrame = _recipe.UsesLiveVideo;
        RetouchKeyFrameText.Text = _recipe.LiveEffect == LiveEffect.LongExposure
            ? L("已选择长曝光：请先在「实况」页切换回其他效果，才能修补。")
            : L("已选择视频中的一帧作为主照片：请先在「实况」页切换回原照片，才能修补。");
        RetouchKeyFrameText.Visibility = keyFrame ? Visibility.Visible : Visibility.Collapsed;
        RetouchTools.Opacity = keyFrame ? 0.4 : 1;
        RetouchTools.IsHitTestVisible = !keyFrame;

        bool pending = _retouchBusy || (!want.Equals(_retouchedFor) && !want.IsIdentity);
        RetouchBusyRing.IsActive = pending;
        RetouchRing.IsActive = pending && _mode == Mode.Retouch;
        RetouchRing.Visibility = RetouchRing.IsActive ? Visibility.Visible : Visibility.Collapsed;

        int n = _recipe.Retouch.Strokes.Count;
        RetouchStatusText.Text = pending ? L("正在修补…")
            : n == 0 ? (RetouchService.ModelInstalled ? L("使用修补模型修补。") : L("使用内置修补方式（未下载修补模型）。"))
            : L($"已涂抹 {n} 笔。撤销（Ctrl+Z）可移除最后一笔。");

        string? hint = null;
        if (_retouchError is not null) hint = _retouchError;
        else if (n > ManyStrokes) hint = L("修补痕迹过多，建议先导出一张再继续。");
        else if (!RetouchService.ModelInstalled && _recipe.Retouch.Strokes.Any(s => s.IsModel))
            hint = L("此照片使用修补模型修补，下载修补模型后可还原相同效果（设置 › 搜索 › 修补模型）。");
        else if (_largeHintNow) hint = L("涂抹范围较大：下载修补模型可获得更自然的效果（设置 › 搜索 › 修补模型）。");
        RetouchHintText.Text = hint ?? "";
        RetouchHintText.Visibility = hint is null ? Visibility.Collapsed : Visibility.Visible;
        UpdatePickUi();
    }

    private void BrushSlider_ValueChanged(object sender, RangeBaseValueChangedEventArgs e)
    {
        if (BrushSizeText is null) return;
        BrushSizeText.Text = $"{e.NewValue:0.#}%";
        if (_mode == Mode.Retouch) Preview.Invalidate();
    }

    private void ShowStrokes_Toggled(object sender, RoutedEventArgs e) => Preview.Invalidate();

    private void OnRetouchModelChanged() => DispatcherQueue.TryEnqueue(() =>
    {
        if (!IsOpen) return;
        // 模型下载完 / 删了：键变了，重补
        _retouchedFor = RetouchSettings.None;
        EnsureRetouch();
    });

    // ---------------- 涂 ----------------

    private bool CanPaint => _mode == Mode.Retouch && !_comparing && _fit.Width > 0 && _still is not null
                             && !_recipe.UsesLiveVideo && _photoW > 0;

    private bool RetouchPointerPressed(PointerRoutedEventArgs e)
    {
        if (!CanPaint) return false;
        if (_pickMode) return PickPointerPressed(e);
        var pt = e.GetCurrentPoint(Preview);
        if (pt.PointerDeviceType == PointerDeviceType.Mouse && !pt.Properties.IsLeftButtonPressed) return false;
        var p = pt.Position;
        if (!_fit.Contains(p)) return false;
        _paint = [];
        AddPaintPoint(p);
        _lastPaintScreen = p;
        _hover = p;
        Preview.CapturePointer(e.Pointer);
        Preview.Invalidate();
        return true;
    }

    private bool RetouchPointerMoved(PointerRoutedEventArgs e)
    {
        if (_mode != Mode.Retouch) return false;
        if (_pickMode) { PickPointerMoved(e); return true; }
        var p = e.GetCurrentPoint(Preview).Position;
        _hover = _fit.Contains(p) ? p : null;
        if (_paint is not null)
        {
            double dx = p.X - _lastPaintScreen.X, dy = p.Y - _lastPaintScreen.Y;
            if (dx * dx + dy * dy >= 4)
            {
                AddPaintPoint(p);
                _lastPaintScreen = p;
            }
        }
        Preview.Invalidate();
        return true;
    }

    private bool RetouchPointerReleased()
    {
        if (_paint is not { } pts) return false;
        _paint = null;
        Preview.ReleasePointerCaptures();
        var stroke = new RetouchStroke
        {
            Radius = BrushRadius,
            Points = [.. pts],
            How = RetouchService.ModelInstalled ? RetouchStroke.HowModel : RetouchStroke.HowClassic,
        }.Normalized();
        if (stroke is not null && !_recipe.UsesLiveVideo)
        {
            _largeHintNow = false;
            Apply(null, _recipe with { Retouch = _recipe.Retouch.Add(stroke) });
            Changed();
        }
        Preview.Invalidate();
        return true;
    }

    private void RetouchPointerExited()
    {
        if (_mode != Mode.Retouch || _paint is not null) return;
        _hover = null;
        _pickHover = -1;
        Preview.Invalidate();
    }

    private void AddPaintPoint(Point screen)
    {
        if (_paint is null || _srcW <= 0) return;
        var s = Vector2.Transform(new Vector2((float)screen.X, (float)screen.Y), _screenToSrc);
        _paint.Add(Math.Clamp(s.X / _srcW, 0, 1));
        _paint.Add(Math.Clamp(s.Y / _srcH, 0, 1));
    }

    // ---------------- 画 ----------------

    /// <summary>记下这次预览的换算（Preview_Draw 调用）：<paramref name="m"/> 是源图像素 → 预览离屏图像素，再缩放 1/rs 贴到 _fit。</summary>
    private void SetPreviewMapping(double srcW, double srcH, GeometrySettings g, bool applyCrop, double f)
    {
        _srcW = srcW;
        _srcH = srcH;
        _srcToScreen = EditPipeline.GeometryMatrix(srcW, srcH, g, applyCrop, f)
                       * Matrix3x2.CreateTranslation((float)_fit.X, (float)_fit.Y);
        if (!Matrix3x2.Invert(_srcToScreen, out _screenToSrc)) _screenToSrc = Matrix3x2.Identity;
    }

    /// <summary>半透明红色：正在涂的一笔、还没补好的笔；开了「显示涂过的地方」时所有的笔。外加画笔圆圈。</summary>
    private void DrawRetouchOverlay(CanvasDrawingSession ds)
    {
        if (_srcW <= 0) return;
        var strokes = new List<(double R, IReadOnlyList<double> Pts, bool Fill)>();
        var all = _recipe.Retouch.Strokes;
        int done = _retouchedFor.Strokes.Count;
        bool prefix = done <= all.Count && Enumerable.Range(0, done).All(i => all[i].Equals(_retouchedFor.Strokes[i]));
        int from = ShowStrokesSwitch.IsOn ? 0 : prefix ? done : all.Count;   // 平时只画还没补好的
        for (int i = from; i < all.Count; i++) strokes.Add((all[i].Radius, all[i].Points, all[i].Fill));
        if (_paint is { Count: > 0 } p) strokes.Add((BrushRadius, p, false));

        double longSide = Math.Max(_srcW, _srcH);
        float scale = new Vector2(_srcToScreen.M11, _srcToScreen.M12).Length();   // 源图 1 像素在屏幕上多长
        if (strokes.Count > 0)
        {
            using var cl = new CanvasCommandList(ds);
            using (var cds = cl.CreateDrawingSession())
            {
                var style = new CanvasStrokeStyle { StartCap = CanvasCapStyle.Round, EndCap = CanvasCapStyle.Round, LineJoin = CanvasLineJoin.Round };
                var red = Color.FromArgb(255, 255, 40, 40);
                foreach (var (r, pts, fill) in strokes)
                {
                    float w = (float)(2 * r * longSide * scale);
                    var a = ToScreen(pts[0], pts[1]);
                    if (fill)
                    {
                        // 点选的一笔：填满的多边形
                        using var fb = new CanvasPathBuilder(cds);
                        fb.BeginFigure(a);
                        for (int i = 2; i + 1 < pts.Count; i += 2) fb.AddLine(ToScreen(pts[i], pts[i + 1]));
                        fb.EndFigure(CanvasFigureLoop.Closed);
                        using var fg = CanvasGeometry.CreatePath(fb);
                        cds.FillGeometry(fg, red);
                        cds.DrawGeometry(fg, red, 3f);
                        continue;
                    }
                    if (pts.Count == 2) { cds.FillCircle(a, w / 2, red); continue; }
                    using var pb = new CanvasPathBuilder(cds);
                    pb.BeginFigure(a);
                    for (int i = 2; i + 1 < pts.Count; i += 2) pb.AddLine(ToScreen(pts[i], pts[i + 1]));
                    pb.EndFigure(CanvasFigureLoop.Open);
                    using var geo = CanvasGeometry.CreatePath(pb);
                    cds.DrawGeometry(geo, red, w, style);
                }
            }
            // 先画成不透明的再整体半透明：笔画重叠的地方不会更深
            using var faded = new Microsoft.Graphics.Canvas.Effects.OpacityEffect { Source = cl, Opacity = 0.45f };
            using (ds.CreateLayer(1f, _fit)) ds.DrawImage(faded);
        }

        DrawPickHover(ds);

        if (_hover is { } h && CanPaint && !_pickMode)
        {
            float rr = (float)(BrushRadius * longSide * scale);
            ds.DrawCircle((float)h.X, (float)h.Y, rr, Color.FromArgb(200, 0, 0, 0), 2.5f);
            ds.DrawCircle((float)h.X, (float)h.Y, rr, Color.FromArgb(230, 255, 255, 255), 1.2f);
        }

        // 小转圈放在最后一笔没补好的那一笔中间
        if (RetouchRing.IsActive && all.Count > 0)
        {
            var last = all[^1].Points;
            double sx = 0, sy = 0;
            int n = last.Length / 2;
            for (int i = 0; i < n; i++) { sx += last[2 * i]; sy += last[2 * i + 1]; }
            var c = ToScreen(sx / n, sy / n);
            RetouchRing.Margin = new Thickness(Math.Clamp(c.X - 14, 0, Math.Max(0, Preview.ActualWidth - 28)),
                Math.Clamp(c.Y - 14, 0, Math.Max(0, Preview.ActualHeight - 28)), 0, 0);
        }
    }

    private Vector2 ToScreen(double nx, double ny) =>
        Vector2.Transform(new Vector2((float)(nx * _srcW), (float)(ny * _srcH)), _srcToScreen);

    // ---------------- 实况：换主照片会去掉修补 ----------------

    /// <summary>有修补时先确认（第 2 节）。返回 false = 不换。</summary>
    private async Task<bool> ConfirmDropRetouchAsync(bool longExposure)
    {
        if (_recipe.Retouch.IsIdentity) return true;
        var dialog = new ContentDialog
        {
            XamlRoot = XamlRoot,
            RequestedTheme = ElementTheme.Dark,
            Title = longExposure ? L("选择长曝光将移除修补") : L("更换主照片将移除修补"),
            Content = longExposure
                ? L("修补基于原照片，长曝光无法使用。是否更换？（更换后可撤销）")
                : L("修补基于原照片，更换为视频中的一帧后将无法使用。是否更换？（更换后可撤销）"),
            PrimaryButtonText = L("更换"),
            CloseButtonText = L("取消"),
            DefaultButton = ContentDialogButton.Close,
        };
        return await dialog.ShowAsync() == ContentDialogResult.Primary;
    }
}
