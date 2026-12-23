using System;
using System.Collections.Generic;
using System.Linq;
using System.Numerics;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.Graphics.Canvas;
using Microsoft.Graphics.Canvas.Geometry;
using Microsoft.UI.Input;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Input;
using SmartPhoto.Core.Cutout;
using SmartPhoto.Core.Editing;
using SmartPhoto.Core.Retouching;
using SmartPhoto.Imaging;
using Windows.UI;

namespace SmartPhoto.Controls.Editor;

/// <summary>
/// 修补页的「点选」（docs/design/subject-cutout.md 第 4 节）：鼠标放在人或东西上它亮出轮廓，点一下把它整个补掉。
/// 在修补前的原照片（转正后、不带别的编辑）上找主体，轮廓存成填满的多边形笔画（<see cref="RetouchStroke.Fill"/>），
/// 和画笔一样撤销、重算；配方不依赖模型。
/// </summary>
public sealed partial class PhotoEditor
{
    private bool _pickMode;
    private CutoutSession? _pickSession;
    private string? _pickError;
    private bool _pickLoading;
    private CancellationTokenSource? _pickCts;
    private int _pickHover = -1;
    private readonly Dictionary<int, List<double[]>> _pickPolygons = [];
    private bool _pickApplying;

    private void ResetPick()
    {
        _pickCts?.Cancel();
        _pickCts = null;
        _pickSession = null;
        _pickError = null;
        _pickLoading = false;
        _pickHover = -1;
        _pickPolygons.Clear();
        _pickApplying = false;
    }

    private void RetouchModeChoice_SelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        _pickMode = RetouchModeChoice.SelectedIndex == 1;
        BrushSizePanel.Visibility = _pickMode ? Visibility.Collapsed : Visibility.Visible;
        _hover = null;
        _pickHover = -1;
        if (_pickMode) _ = EnsurePickSessionAsync();
        UpdatePickUi();
        Preview.Invalidate();
    }

    /// <summary>点选要的会话：第一次切到点选时在后台找主体（同一张照片只找一次）。</summary>
    private async Task EnsurePickSessionAsync()
    {
        if (_pickSession is not null || _pickLoading || _photoPath is not { } path) return;
        if (!CutoutService.ModelInstalled) { UpdatePickUi(); return; }
        _pickLoading = true;
        _pickError = null;
        var cts = new CancellationTokenSource();
        _pickCts = cts;
        UpdatePickUi();
        try
        {
            var session = await CutoutService.OpenAsync(path, null, null, cts.Token);
            if (cts.IsCancellationRequested || path != _photoPath) return;
            _pickSession = session;
            if (session.Subjects.Subjects.Count == 0) _pickError = L("此照片中未找到人物或物体，请使用画笔涂抹。");
        }
        catch (OperationCanceledException) { }
        catch (Exception ex)
        {
            App.LogCrash("修补：点选找主体", ex);
            _pickError = L($"识别失败：{ex.Message}");
        }
        finally
        {
            if (ReferenceEquals(cts, _pickCts))
            {
                _pickLoading = false;
                UpdatePickUi();
                Preview.Invalidate();
            }
        }
    }

    private void UpdatePickUi()
    {
        if (RetouchPickText is null) return;
        string text = !CutoutService.ModelInstalled ? L("需要先下载主体提取模型（设置 › 搜索 › 主体提取模型）。")
            : _pickLoading ? L("正在查找照片中的人物和物体…")
            : _pickError ?? (_pickApplying ? L("正在提取此对象…") : L("将鼠标悬停在人物或物体上，点击即可完全移除。"));
        RetouchPickText.Text = text;
        RetouchPickPanel.Visibility = _pickMode ? Visibility.Visible : Visibility.Collapsed;
    }

    private bool CanPick => _pickMode && CanPaint && _pickSession is not null && !_pickApplying;

    /// <summary>屏幕上的点 → 原照片上的哪个主体（-1 = 没有）。</summary>
    private int PickAt(Windows.Foundation.Point screen)
    {
        if (_pickSession is not { } s || _srcW <= 0 || !_fit.Contains(screen)) return -1;
        var p = Vector2.Transform(new Vector2((float)screen.X, (float)screen.Y), _screenToSrc);
        return Controls.SubjectPickState.HitTest(s.Subjects, p.X / _srcW, p.Y / _srcH);
    }

    private void PickPointerMoved(PointerRoutedEventArgs e)
    {
        int k = CanPick ? PickAt(e.GetCurrentPoint(Preview).Position) : -1;
        if (k == _pickHover) return;
        _pickHover = k;
        if (k >= 0 && !_pickPolygons.ContainsKey(k) && _pickSession is { } s)
        {
            // 轮廓在后台算，算好了再画
            _ = Task.Run(() => s.Polygons([k])).ContinueWith(t =>
            {
                if (t.IsCompletedSuccessfully) DispatcherQueue.TryEnqueue(() =>
                {
                    if (!ReferenceEquals(s, _pickSession)) return;
                    _pickPolygons[k] = t.Result;
                    Preview.Invalidate();
                });
            }, TaskScheduler.Default);
        }
        Preview.Invalidate();
    }

    private bool PickPointerPressed(PointerRoutedEventArgs e)
    {
        var pt = e.GetCurrentPoint(Preview);
        if (pt.PointerDeviceType == PointerDeviceType.Mouse && !pt.Properties.IsLeftButtonPressed) return false;
        if (!CanPick) return true;
        int k = PickAt(pt.Position);
        if (k >= 0) _ = ApplyPickAsync(k);
        return true;
    }

    /// <summary>点了第 <paramref name="k"/> 个：CPU 上先对着它的框抠细，轮廓变成笔画（一次撤销）。</summary>
    private async Task ApplyPickAsync(int k)
    {
        if (_pickSession is not { } s) return;
        _pickApplying = true;
        UpdatePickUi();
        var ct = _pickCts?.Token ?? CancellationToken.None;
        try
        {
            var rings = await Task.Run(() =>
            {
                s.Refine(k, ct);
                return s.Polygons([k]);
            }, ct);
            if (!ReferenceEquals(s, _pickSession) || _recipe.UsesLiveVideo) return;
            var how = RetouchService.ModelInstalled ? RetouchStroke.HowModel : RetouchStroke.HowClassic;
            var strokes = rings.Select(r => new RetouchStroke { Points = r, Fill = true, How = how }.Normalized())
                .OfType<RetouchStroke>().ToList();
            if (strokes.Count == 0) return;
            var retouch = _recipe.Retouch;
            foreach (var st in strokes) retouch = retouch.Add(st);
            _largeHintNow = false;
            _pickHover = -1;
            _pickPolygons.Clear();   // 抠细以后别的主体的轮廓也可能变
            Apply(null, _recipe with { Retouch = retouch });
            Changed();
        }
        catch (OperationCanceledException) { }
        catch (Exception ex)
        {
            App.LogCrash("修补：点选", ex);
            _pickError = L($"选择失败：{ex.Message}");
        }
        finally
        {
            _pickApplying = false;
            UpdatePickUi();
            Preview.Invalidate();
        }
    }

    /// <summary>鼠标下面那个主体的轮廓：淡青色填满 + 白边。</summary>
    private void DrawPickHover(CanvasDrawingSession ds)
    {
        if (!_pickMode || _pickHover < 0 || !_pickPolygons.TryGetValue(_pickHover, out var rings) || rings.Count == 0) return;
        using var pb = new CanvasPathBuilder(ds);
        pb.SetFilledRegionDetermination(CanvasFilledRegionDetermination.Alternate);
        foreach (var r in rings)
        {
            if (r.Length < 6) continue;
            pb.BeginFigure(ToScreen(r[0], r[1]));
            for (int i = 2; i + 1 < r.Length; i += 2) pb.AddLine(ToScreen(r[i], r[i + 1]));
            pb.EndFigure(CanvasFigureLoop.Closed);
        }
        using var geo = CanvasGeometry.CreatePath(pb);
        using (ds.CreateLayer(1f, _fit))
        {
            ds.FillGeometry(geo, Color.FromArgb(90, 80, 200, 255));
            ds.DrawGeometry(geo, Color.FromArgb(200, 0, 0, 0), 3f);
            ds.DrawGeometry(geo, Color.FromArgb(240, 255, 255, 255), 1.5f);
        }
    }
}
