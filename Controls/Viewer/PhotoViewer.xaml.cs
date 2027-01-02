using System;
using System.Collections.Generic;
using System.IO;
using System.Numerics;
using System.Runtime.InteropServices.WindowsRuntime;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.UI.Composition;

using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Hosting;
using Microsoft.UI.Xaml.Input;
using Microsoft.UI.Xaml.Media.Imaging;
using SmartPhoto.Core.Thumbnails;
using SmartPhoto.Core.Timeline;
using SmartPhoto.Imaging;
using Windows.Graphics.Imaging;
using Windows.Storage.Streams;
using Windows.System;
using SmartPhoto.ViewModels;

namespace SmartPhoto.Controls.Viewer;

/// <summary>
/// 大图查看。三级清晰度：
///   1) 先用缩略图（已在缓存里）立刻铺满，打开不会有空白；
///   2) 按屏幕尺寸解码（含前后各一张预取），通常一两百毫秒内换成清晰图；
///   3) 放大到超过屏幕分辨率时，再解一张原图尺寸的（有像素上限）替换上去。
/// 显示尺寸始终是"适应窗口"的大小，放大靠 ScrollViewer 的 ZoomFactor，换图时画面不会跳。
/// </summary>
public sealed partial class PhotoViewer : UserControl
{
    private const int CacheCapacity = 5;              // 当前 + 前后各两张

    private ThumbnailService? _thumbnails;
    private TimelineIndex _index = TimelineIndex.Empty;
    private int _current = -1;
    private CancellationTokenSource? _showCts;

    // 当前这张的状态
    private uint _origW, _origH;          // 原图转正后的像素尺寸（0 表示还不知道）
    private uint _displayedPixelWidth;    // 当前显示的位图宽度（像素）
    private bool _fullResAttempted;
    private bool _showPending;            // ShowAtAsync 时查看器还没有尺寸，等 SizeChanged 再画
    private DateTime _lastWheelNav;

    /// <summary>屏幕尺寸解码结果的小缓存（按照片 id），供前后翻页立即显示。</summary>
    private readonly Dictionary<long, Decoded> _cache = new();
    private readonly LinkedList<long> _lru = new();

    /// <param name="Recipe">渲染时用的编辑配方（没编辑过为 null）；放大看原尺寸时要用同一份。</param>
    private sealed record Decoded(SoftwareBitmap Bitmap, uint OrigW, uint OrigH, double BoxW, double BoxH,
        Core.Editing.EditRecipe? Recipe = null);

    /// <summary>关闭时触发，参数是最后看的那张照片的 id（时间线滚动到它）。</summary>
    public event EventHandler<long>? Closed;

    public PhotoViewer()
    {
        InitializeComponent();
        Scroller.ViewChanged += Scroller_ViewChanged;
        Scroller.SizeChanged += (_, e) =>
        {
            // 从隐藏变可见时的第一次 SizeChanged（之前尺寸是 0）不处理：Open 里已经排好版并开始了飞入动画，
            // 这里再重显示一次会打断它。之后窗口真的改变大小时才重新排版。
            // 例外：打开时还没有尺寸（窗口最小化着启动），那次什么都没画，现在补上。
            if (e.PreviousSize.Width <= 0 || e.PreviousSize.Height <= 0)
            {
                if (_showPending && IsOpen && !_closing && _current >= 0) _ = ShowAtAsync(_current);
                return;
            }
            if (IsOpen && !_closing && _current >= 0) _ = ShowAtAsync(_current);
        };
        Scroller.AddHandler(PointerWheelChangedEvent, new PointerEventHandler(OnWheel), handledEventsToo: true);
        _hostVisual = Motion.VisualOf(ImageHost);
        InitZoomBar();
    }

    public bool IsOpen => Visibility == Visibility.Visible;

    /// <summary>
    /// 关闭时问外面：这张照片在时间线上的格子现在在哪（相对本控件的矩形）。
    /// 外面负责先把时间线滚到能看见它。返回 null 就只做淡出。
    /// </summary>
    public Func<long, Windows.Foundation.Rect?>? CloseTargetResolver { get; set; }

    /// <param name="source">被点击的格子（用来做飞入动画和占位图），可以为 null。</param>
    /// <param name="trash">列表是「最近删除」（顶栏换成恢复 / 删除）。</param>
    public void Open(TimelineIndex index, int photoIndex, FrameworkElement? source = null, bool trash = false)
    {
        if (index.Count == 0) return;
        _index = index;
        IsFolderMode = false;
        IsTrashMode = trash;
        _closing = false;
        ResetVisuals();
        Visibility = Visibility.Visible;
        UpdateLayout();   // 马上拿到尺寸，才能算出飞入的起止位置
        Focus(FocusState.Programmatic);
        // 从格子点进来时，点击事件处理完之后焦点会被时间线拿回去（方向键、空格都失灵）：等这一轮事件结束再要一次
        DispatcherQueue.TryEnqueue(Microsoft.UI.Dispatching.DispatcherQueuePriority.Low, () => { if (IsOpen && !_closing) Focus(FocusState.Programmatic); });

        Windows.Foundation.Rect? from = null;
        Microsoft.UI.Xaml.Media.ImageSource? placeholder = null;
        if (source is not null && source.ActualWidth > 0)
        {
            from = source.TransformToVisual(this).TransformBounds(new Windows.Foundation.Rect(0, 0, source.ActualWidth, source.ActualHeight));
            // 格子里已经显示着的缩略图直接拿来垫底，飞入的第一帧就有画面
            placeholder = (source as Border)?.Child switch
            {
                Image img => img.Source,
                Grid g when g.Children.Count > 0 && g.Children[0] is Image gi => gi.Source,
                // 进过多选模式的格子：外面多包了一层（照片层 + 勾选层）
                Grid g when g.Children.Count > 0 && g.Children[0] is Grid g2 && g2.Children.Count > 0 && g2.Children[0] is Image gi2 => gi2.Source,
                _ => null,
            };
        }
        _ = ShowAtAsync(Math.Clamp(photoIndex, 0, index.Count - 1), flyFrom: from, placeholder: placeholder);
    }

    public void Close()
    {
        if (!IsOpen || _closing) return;
        _closing = true;
        _showCts?.Cancel();
        UpdateZoomBar();
        StopLive(immediate: false);
        PauseVideoForClose();
        ResetText();
        ResetLookup();
        ExitSubjectMode();
        var id = _current >= 0 && _current < _index.Count ? _index.Photos[_current].Id : -1;

        // 放大状态下飞回格子会很怪，只做淡出
        Windows.Foundation.Rect? target = null;
        if (Motion.Enabled && Scroller.ZoomFactor <= 1.01f && id >= 0)
            target = CloseTargetResolver?.Invoke(id);

        if (!Motion.Enabled)
        {
            FinishClose(id);
            return;
        }

        var c = _hostVisual.Compositor;
        var batch = c.CreateScopedBatch(CompositionBatchTypes.Animation);
        if (target is { } t) PlayFly(t, reverse: true);
        else
        {
            _hostVisual.StartAnimation("Opacity", Motion.Scalar(c, 1, 0, Motion.Fast));
            _hostVisual.StartAnimation("Scale", Motion.Vector(c, Vector3.One, new Vector3(0.94f, 0.94f, 1), Motion.Fast, Motion.EaseOut(c)));
        }
        FadeChrome(visible: false, Motion.Fast);
        batch.End();
        batch.Completed += (_, _) => DispatcherQueue.TryEnqueue(() => FinishClose(id));
    }

    private void FinishClose(long photoId)
    {
        Visibility = Visibility.Collapsed;
        UnloadLive();
        UnloadVideo();
        if (Editor.IsOpen) Editor.Close();
        FullImage.Source = null;
        ThumbImage.Source = null;
        ClearCache();
        ResetVisuals();
        _current = -1;
        _closing = false;
        Closed?.Invoke(this, photoId);
        IsFolderMode = false;
        IsTrashMode = false;
    }

    // ---------------- 动效 ----------------

    private readonly Visual _hostVisual;
    private InsetClip? _hostClip;
    private bool _closing;

    /// <summary>把所有动画属性复位到静止状态（打开前 / 关闭后）。</summary>
    private void ResetVisuals()
    {
        _hostVisual.StopAnimation("Scale");
        _hostVisual.StopAnimation("Translation");
        _hostVisual.StopAnimation("Opacity");
        _hostVisual.Scale = Vector3.One;
        _hostVisual.Properties.InsertVector3("Translation", Vector3.Zero);
        _hostVisual.Opacity = 1;
        _hostVisual.Clip = null;
        _hostClip = null;
        foreach (var v in ChromeVisuals())
        {
            v.StopAnimation("Opacity");
            v.Opacity = 1;
        }
    }

    private Visual[] ChromeVisuals() =>
    [
        ElementCompositionPreview.GetElementVisual(Backdrop),
        ElementCompositionPreview.GetElementVisual(TopBar),
        ElementCompositionPreview.GetElementVisual(PrevButton),
        ElementCompositionPreview.GetElementVisual(NextButton),
        ElementCompositionPreview.GetElementVisual(VideoBar),
    ];

    private void FadeChrome(bool visible, TimeSpan duration)
    {
        var c = _hostVisual.Compositor;
        foreach (var v in ChromeVisuals())
            v.StartAnimation("Opacity", Motion.Scalar(c, visible ? 0 : 1, visible ? 1 : 0, duration));
    }

    /// <summary>
    /// 照片在格子（正方形、居中裁切）和全屏位置（完整画面）之间飞：
    /// 缩放到刚好盖住格子（UniformToFill 的比例），平移让中心对齐，再用 InsetClip 把多出格子的部分裁掉。
    /// 三者一起插值，看起来就是"从格子里展开"。reverse = 从全屏飞回格子。
    /// </summary>
    private void PlayFly(Windows.Foundation.Rect cell, bool reverse)
    {
        var host = ImageHost.TransformToVisual(this).TransformBounds(
            new Windows.Foundation.Rect(0, 0, ImageHost.ActualWidth, ImageHost.ActualHeight));
        if (host.Width <= 0 || host.Height <= 0 || cell.Width <= 0) return;

        var c = _hostVisual.Compositor;
        var ease = Motion.EaseOut(c);
        var d = Motion.Normal;

        float s = (float)Math.Max(cell.Width / host.Width, cell.Height / host.Height);
        var shift = new Vector3(
            (float)(cell.X + cell.Width / 2 - (host.X + host.Width / 2)),
            (float)(cell.Y + cell.Height / 2 - (host.Y + host.Height / 2)), 0);
        // 裁切在宿主自己的（未缩放）坐标里：只留下 格子大小 / s 那么大的中间部分
        float insetX = (float)Math.Max(0, (host.Width - cell.Width / s) / 2);
        float insetY = (float)Math.Max(0, (host.Height - cell.Height / s) / 2);

        _hostVisual.CenterPoint = new Vector3((float)host.Width / 2, (float)host.Height / 2, 0);
        _hostClip ??= c.CreateInsetClip();
        _hostVisual.Clip = _hostClip;

        var (s0, s1) = reverse ? (Vector3.One, new Vector3(s, s, 1)) : (new Vector3(s, s, 1), Vector3.One);
        var (t0, t1) = reverse ? (Vector3.Zero, shift) : (shift, Vector3.Zero);
        var (x0, x1) = reverse ? (0f, insetX) : (insetX, 0f);
        var (y0, y1) = reverse ? (0f, insetY) : (insetY, 0f);

        _hostVisual.StartAnimation("Scale", Motion.Vector(c, s0, s1, d, ease));
        _hostVisual.StartAnimation("Translation", Motion.Vector(c, t0, t1, d, ease));
        _hostClip.StartAnimation("LeftInset", Motion.Scalar(c, x0, x1, d, ease));
        _hostClip.StartAnimation("RightInset", Motion.Scalar(c, x0, x1, d, ease));
        _hostClip.StartAnimation("TopInset", Motion.Scalar(c, y0, y1, d, ease));
        _hostClip.StartAnimation("BottomInset", Motion.Scalar(c, y0, y1, d, ease));
    }

    /// <summary>翻页：新照片从前进方向滑入并淡入（方向与 ←/→ 一致）。</summary>
    private void PlaySlideIn(int direction)
    {
        var c = _hostVisual.Compositor;
        float dx = (float)Math.Min(120, Scroller.ActualWidth * 0.12) * Math.Sign(direction);
        _hostVisual.StartAnimation("Translation", Motion.Vector(c, new Vector3(dx, 0, 0), Vector3.Zero, Motion.Fast, Motion.EaseOut(c)));
        _hostVisual.StartAnimation("Opacity", Motion.Scalar(c, 0, 1, Motion.Fast));
    }

    // ---------------- 显示一张 ----------------

    /// <param name="flyFrom">打开时被点格子的位置：从那里飞入。</param>
    /// <param name="placeholder">打开时格子里现成的缩略图，先垫上。</param>
    /// <param name="slideFrom">翻页方向（+1 下一张 / -1 上一张），0 表示不做滑入。</param>
    private async Task ShowAtAsync(int i, Windows.Foundation.Rect? flyFrom = null,
        Microsoft.UI.Xaml.Media.ImageSource? placeholder = null, int slideFrom = 0)
    {
        _showCts?.Cancel();
        var cts = new CancellationTokenSource();
        _showCts = cts;
        var ct = cts.Token;

        _current = i;
        _showPending = Scroller.ActualWidth <= 0 || Scroller.ActualHeight <= 0;
        if (_showPending) return;
        var photo = _index.Photos[i];
        UpdateInfo(i);
        OnPhotoChangedForLive(photo.Id);
        OnPhotoChangedForText(photo);
        OnPhotoChangedForLookup(photo);
        OnPhotoChangedForSubject();
        if (!photo.IsVideo && IsVideoShown) UnloadVideo();   // 从视频翻到照片：马上停
        ErrorText.Visibility = Visibility.Collapsed;
        _fullResAttempted = false;
        _displayedPixelWidth = 0;
        _currentRecipe = null;
        _zoomTarget = null;
        Scroller.ChangeView(0, 0, 1, disableAnimation: true);

        // 先用数据库里的尺寸摆好位置（转正后），解码完再以解码器给的为准
        bool swap = photo.Orientation is >= 5 and <= 8;
        _origW = (uint)(swap ? photo.Height : photo.Width);
        _origH = (uint)(swap ? photo.Width : photo.Height);
        LayoutHost();
        if (Scroller.ZoomFactor > 1.001f) _ = EnsureZoomResetAsync(ct);

        // 动效：先排好版再开始（要用到宿主的最终位置）
        if (Motion.Enabled && (flyFrom is not null || slideFrom != 0))
        {
            UpdateLayout();
            if (placeholder is not null && !_cache.ContainsKey(photo.Id))
            {
                FullImage.Source = null;
                ThumbImage.Source = placeholder;
            }
            if (flyFrom is { } rect)
            {
                PlayFly(rect, reverse: false);
                FadeChrome(visible: true, Motion.Normal);
            }
            else
            {
                PlaySlideIn(slideFrom);
            }
        }
        else if (placeholder is not null)
        {
            ThumbImage.Source = placeholder;
        }

        var path = _index.GetFullPath(i);
        double rs = XamlRoot?.RasterizationScale ?? 1.0;
        double boxW = Math.Max(1, ImageHost.Width * rs), boxH = Math.Max(1, ImageHost.Height * rs);
        if (double.IsNaN(boxW) || _origW == 0) { boxW = Scroller.ActualWidth * rs; boxH = Scroller.ActualHeight * rs; }

        // 视频：缩略图垫底，打开文件自动播放，不做照片的解码
        if (photo.IsVideo)
        {
            LoadingRing.IsActive = false;
            FullImage.Source = null;
            if (_videoPhotoId != photo.Id && placeholder is null)
            {
                ThumbImage.Source = null;
                _ = ShowThumbnailAsync(i, ct);
            }
            ShowVideo(photo.Id, path);
            Prefetch(i, ct);
            return;
        }

        // 1) 缓存里有屏幕尺寸的：直接显示
        if (_cache.TryGetValue(photo.Id, out var hit) && hit.BoxW >= boxW * 0.9 && hit.BoxH >= boxH * 0.9)
        {
            Touch(photo.Id);
            ThumbImage.Source = null;
            SetEditedState(hit.Recipe is not null);
            _currentRecipe = hit.Recipe;
            await SetFullAsync(hit, ct);
            Prefetch(i, ct);
            return;
        }

        // 2) 缩略图垫底（打开时已经用格子里现成的图垫上了，就不再另外加载）
        FullImage.Source = null;
        if (placeholder is null)
        {
            ThumbImage.Source = null;
            _ = ShowThumbnailAsync(i, ct);
        }

        // 3) 屏幕尺寸解码（编辑过的按配方渲染）
        LoadingRing.IsActive = true;
        try
        {
            var recipe = await Task.Run(() => GetRecipe(photo.Id), ct);
            if (ct.IsCancellationRequested) return;
            SetEditedState(recipe is not null);
            _currentRecipe = recipe;
            var decoded = await DecodeAsync(photo.Id, path, recipe, boxW, boxH, ct);
            if (ct.IsCancellationRequested) { decoded.Bitmap.Dispose(); return; }
            Remember(photo.Id, decoded);
            await SetFullAsync(decoded, ct);
            Prefetch(i, ct);
        }
        catch (OperationCanceledException) { }
        catch (Exception ex)
        {
            if (!ct.IsCancellationRequested)
            {
                ErrorText.Text = File.Exists(path)
                    ? L($"无法打开此照片\n{ex.Message}")
                    : L($"文件已不存在\n{path}");
                ErrorText.Visibility = Visibility.Visible;
            }
        }
        finally
        {
            if (!ct.IsCancellationRequested) LoadingRing.IsActive = false;
        }
    }

    private async Task<Decoded> DecodeAsync(long photoId, string path, Core.Editing.EditRecipe? recipe, double boxW, double boxH, CancellationToken ct)
    {
        var (bmp, ow, oh) = await PhotoDecode.ToFitAsync(path, recipe, () => LiveVideoFor(photoId, recipe), boxW, boxH, PhotoDecode.ScreenMaxPixels, ct);
        return new Decoded(bmp, ow, oh, boxW, boxH, recipe);
    }

    private async Task SetFullAsync(Decoded d, CancellationToken ct)
    {
        if (_current >= 0 && _current < _index.Count) SetDetailText(_current, d.OrigW, d.OrigH);
        if (_origW != d.OrigW || _origH != d.OrigH)
        {
            // 数据库里没有尺寸或者不准：以解码器为准重新摆
            _origW = d.OrigW;
            _origH = d.OrigH;
            LayoutHost();
        }
        var source = new SoftwareBitmapSource();
        await source.SetBitmapAsync(d.Bitmap);
        if (ct.IsCancellationRequested) return;
        FullImage.Source = source;
        ThumbImage.Source = null;
        _displayedPixelWidth = (uint)d.Bitmap.PixelWidth;
        UpdateMaxZoom();
    }

    private async Task ShowThumbnailAsync(int i, CancellationToken ct)
    {
        if (_thumbnails is null || IsLoose(i)) return;   // 库外文件没有缩略图缓存，等解码就好
        try
        {
            var path = await _thumbnails.RequestAsync(_index.GetThumbnailKey(i), ct);
            if (path is null || ct.IsCancellationRequested) return;
            var bytes = await File.ReadAllBytesAsync(path, ct);
            using var stream = new InMemoryRandomAccessStream();
            await stream.WriteAsync(bytes.AsBuffer());
            stream.Seek(0);
            var bmp = new BitmapImage();
            await bmp.SetSourceAsync(stream);
            // 清晰图已经到了就不用垫了
            if (!ct.IsCancellationRequested && FullImage.Source is null) ThumbImage.Source = bmp;
        }
        catch (Exception) { }
    }

    /// <summary>后台解前后各一张（再远的不预取，免得机械硬盘上抢了当前这张的读盘）。</summary>
    private void Prefetch(int i, CancellationToken ct)
    {
        double rs = XamlRoot?.RasterizationScale ?? 1.0;
        double boxW = Scroller.ActualWidth * rs, boxH = Scroller.ActualHeight * rs;
        foreach (var j in new[] { i + 1, i - 1 })
        {
            if (j < 0 || j >= _index.Count || _index.Photos[j].IsVideo) continue;
            var id = _index.Photos[j].Id;
            if (_cache.ContainsKey(id)) continue;
            var path = _index.GetFullPath(j);
            _ = Task.Run(async () =>
            {
                try
                {
                    var d = await DecodeAsync(id, path, GetRecipe(id), boxW, boxH, ct);
                    DispatcherQueue.TryEnqueue(() =>
                    {
                        if (ct.IsCancellationRequested || !IsOpen) d.Bitmap.Dispose();
                        else Remember(id, d);
                    });
                }
                catch (Exception) { }
            });
        }
    }

    // ---------------- 尺寸与缩放 ----------------

    /// <summary>把图像宿主设成"适应窗口"的尺寸（逻辑像素）。小图也放大铺满，和 iOS 一致。</summary>
    private void LayoutHost()
    {
        double vw = Scroller.ActualWidth, vh = Scroller.ActualHeight;
        if (_origW == 0 || _origH == 0 || vw <= 0 || vh <= 0)
        {
            ImageHost.Width = Math.Max(1, vw);
            ImageHost.Height = Math.Max(1, vh);
            UpdateZoomBar();
            return;
        }
        double f = Math.Min(vw / _origW, vh / _origH);
        ImageHost.Width = Math.Max(1, _origW * f);
        ImageHost.Height = Math.Max(1, _origH * f);
        UpdateMaxZoom();
    }

    /// <summary>最大放大到原图像素的 2 倍（至少 4 倍）。</summary>
    private void UpdateMaxZoom()
    {
        double rs = XamlRoot?.RasterizationScale ?? 1.0;
        double oneToOne = OneToOneZoom(rs);
        Scroller.MaxZoomFactor = (float)Math.Max(4, oneToOne * 2);
        UpdateZoomBar();
    }

    private double OneToOneZoom(double rs) =>
        _origW == 0 || ImageHost.Width <= 0 || double.IsNaN(ImageHost.Width) ? 1 : _origW / (ImageHost.Width * rs);

    private void Scroller_ViewChanged(object? sender, ScrollViewerViewChangedEventArgs e)
    {
        if (!e.IsIntermediate) _zoomTarget = null;
        UpdateZoomBar();
        if (e.IsIntermediate || _current < 0 || _fullResAttempted) return;
        double rs = XamlRoot?.RasterizationScale ?? 1.0;
        if (!PhotoDecode.NeedsFullResolution(ImageHost.Width, Scroller.ZoomFactor, rs, _displayedPixelWidth, _origW)) return;
        _ = LoadFullResolutionAsync();
    }

    /// <summary>放大超过屏幕分辨率：解原图尺寸（有总像素上限）换上去。只换当前这张，不进缓存。</summary>
    private async Task LoadFullResolutionAsync()
    {
        var ct = _showCts?.Token ?? CancellationToken.None;
        int i = _current;
        _fullResAttempted = true;
        LoadingRing.IsActive = true;
        try
        {
            var recipe = _currentRecipe;
            var path = _index.GetFullPath(i);
            long photoId = _index.Photos[i].Id;
            var (bmp, _, _) = await PhotoDecode.ToFitAsync(path, recipe, () => LiveVideoFor(photoId, recipe), _origW, _origH, PhotoDecode.FullMaxPixels, ct);
            using (bmp)
            {
                if (ct.IsCancellationRequested || i != _current) return;
                var source = new SoftwareBitmapSource();
                await source.SetBitmapAsync(bmp);
                if (ct.IsCancellationRequested || i != _current) return;
                FullImage.Source = source;
                _displayedPixelWidth = (uint)bmp.PixelWidth;
            }
        }
        catch (Exception) { }
        finally
        {
            // _fullResAttempted 保持 true：每张照片只尝试一次，失败了也不在每次缩放时重试
            if (i == _current) LoadingRing.IsActive = false;
        }
    }

    private void ImageHost_DoubleTapped(object sender, DoubleTappedRoutedEventArgs e)
    {
        if (IsVideoShown) return;   // 视频不缩放
        if (Scroller.ZoomFactor > 1.05f)
        {
            Scroller.ChangeView(0, 0, 1);
            return;
        }
        // 放大到原图 1:1（至少 2 倍），以双击的点为中心
        double rs = XamlRoot?.RasterizationScale ?? 1.0;
        float z = (float)Math.Clamp(Math.Max(2, OneToOneZoom(rs)), 1, Scroller.MaxZoomFactor);
        var p = e.GetPosition(ImageHost);
        Scroller.ChangeView(p.X * z - Scroller.ViewportWidth / 2, p.Y * z - Scroller.ViewportHeight / 2, z);
    }

    // ---------------- 翻页与按键 ----------------

    private void Go(int delta)
    {
        if (_index.Count == 0) return;
        int next = _current + delta;
        if (next < 0 || next >= _index.Count) return;
        _ = ShowAtAsync(next, slideFrom: delta > 0 ? 1 : -1);
    }

    private void OnWheel(object sender, PointerRoutedEventArgs e)
    {
        // Ctrl+滚轮交给 ScrollViewer 缩放；放大状态下滚轮用来平移
        if ((e.KeyModifiers & VirtualKeyModifiers.Control) != 0) return;
        if (Scroller.ZoomFactor > 1.01f) return;
        e.Handled = true;
        if (DateTime.UtcNow - _lastWheelNav < TimeSpan.FromMilliseconds(180)) return;
        _lastWheelNav = DateTime.UtcNow;
        int delta = e.GetCurrentPoint(Scroller).Properties.MouseWheelDelta;
        Go(delta < 0 ? 1 : -1);
    }

    private void OnPreviewKeyDown(object sender, KeyRoutedEventArgs e)
    {
        if (Editor.IsOpen) return;   // 编辑器自己处理按键
        // 焦点在文字面板里（选文字、Ctrl+C、方向键移光标）：别把 Delete 当删除照片、方向键当翻页
        if (IsTextInputFocused() && e.Key != VirtualKey.Escape) return;
        if (_subjectOpen && HandleSubjectKey(e.Key)) { e.Handled = true; return; }
        if (HandleCopyPasteKeys(e.Key)) { e.Handled = true; return; }
        if (HandleZoomKey(e.Key)) { e.Handled = true; return; }
        switch (e.Key)
        {
            case VirtualKey.E when CanEdit && !IsTrashMode: Edit_Click(this, new RoutedEventArgs()); e.Handled = true; break;
            case (VirtualKey)190 when CanFavorite && !IsTrashMode: ToggleFavorite(); e.Handled = true; break;   // 句号键
            case VirtualKey.T when CanShowText: ToggleText(); e.Handled = true; break;
            case VirtualKey.L when CanLookup: ToggleLookup(); e.Handled = true; break;   // 视觉查询
            case VirtualKey.S when CanCutout: _ = EnterSubjectModeAsync(); e.Handled = true; break;   // 抠出主体
            case VirtualKey.Delete when IsTrashMode: DeleteNowFlyout.ShowAt(DeleteNowButton); e.Handled = true; break;
            case VirtualKey.Delete when CanTrash: _ = TrashCurrentAsync(); e.Handled = true; break;

            case VirtualKey.Escape: Close(); e.Handled = true; break;
            case VirtualKey.Left: Go(-1); e.Handled = true; break;
            case VirtualKey.Right: Go(1); e.Handled = true; break;
            case VirtualKey.Home: Go(-_current); e.Handled = true; break;
            case VirtualKey.End: Go(_index.Count - 1 - _current); e.Handled = true; break;
            case VirtualKey.Space when IsVideoShown: ToggleVideoPlayback(); e.Handled = true; break;
            case VirtualKey.M when IsVideoShown: ToggleVideoMute(); e.Handled = true; break;
            case VirtualKey.Space when IsEffectLoop: ToggleEffectPause(); e.Handled = true; break;
            case VirtualKey.Space when _livePath is not null: PlayLive(); e.Handled = true; break;
        }
    }

    private void Close_Click(object sender, RoutedEventArgs e) => Close();

    /// <summary>点了信息行里的地名：要在地图上看这张照片（主窗口关掉大图、打开地图）。</summary>
    public event EventHandler<long>? ShowOnMapRequested;

    /// <summary>点了地名：弹小菜单（只有「在地图上看」一项时直接去地图）。</summary>
    private void PlaceButton_Click(object sender, RoutedEventArgs e)
    {
        if (_current < 0 || _current >= _index.Count) return;
        bool rename = PlaceRenameItem.Visibility == Visibility.Visible, locate = PlaceLocateItem.Visibility == Visibility.Visible;
        if (!rename && !locate) { if (AppPurpose.IsFull) PlaceMap_Click(sender, e); return; }
        Microsoft.UI.Xaml.Controls.Primitives.FlyoutBase.ShowAttachedFlyout(PlaceButton);
    }

    private void PlaceMap_Click(object sender, RoutedEventArgs e)
    {
        if (_current >= 0 && _current < _index.Count) ShowOnMapRequested?.Invoke(this, _index.Photos[_current].Id);
    }

    /// <summary>点了地名菜单里的「改地名…」：主窗口弹改地名对话框（docs/design/place-override.md）。</summary>
    public event EventHandler<long>? RenamePlaceRequested;

    private void PlaceRename_Click(object sender, RoutedEventArgs e)
    {
        if (_current >= 0 && _current < _index.Count) RenamePlaceRequested?.Invoke(this, _index.Photos[_current].Id);
    }
    /// <summary>点了日期：要调整这张照片的拍摄日期和时间（主窗口弹对话框）。</summary>
    public event EventHandler<long>? AdjustDateRequested;

    private void DateButton_Click(object sender, RoutedEventArgs e)
    {
        if (_current >= 0 && _current < _index.Count) AdjustDateRequested?.Invoke(this, _index.Photos[_current].Id);
    }

    /// <summary>点了地名旁的铅笔或「添加位置」：要调整这张照片的位置（主窗口打开调整位置面板）。</summary>
    public event EventHandler<long>? AdjustLocationRequested;

    private void EditPlace_Click(object sender, RoutedEventArgs e)
    {
        if (_current >= 0 && _current < _index.Count) AdjustLocationRequested?.Invoke(this, _index.Photos[_current].Id);
    }

    /// <summary>这张照片里认出的人和宠物（id、显示的名字）。null 时不显示「人物」一行。</summary>
    public Func<long, System.Threading.Tasks.Task<IReadOnlyList<(long Id, string Label)>>>? PeopleResolver { get; set; }

    /// <summary>点了信息里的人名：要看这个人的照片（主窗口关掉大图、打开他 / 她的照片）。</summary>
    public event EventHandler<long>? ShowPersonRequested;

    private int _peopleSeq;

    /// <summary>「人物」一行：后台查，查完时还是这张才显示。</summary>
    private async void UpdatePeople(Core.Timeline.TimelinePhoto p)
    {
        int seq = ++_peopleSeq;
        PeopleRow.Visibility = Visibility.Collapsed;
        PeopleLinks.Children.Clear();
        if (PeopleResolver is null || AppPurpose.IsSimple || p.IsVideo || IsTrashMode || Core.Timeline.FolderView.IsLoose(p)) return;
        try
        {
            var people = await PeopleResolver(p.Id);
            if (seq != _peopleSeq || people.Count == 0) return;
            for (int k = 0; k < people.Count; k++)
            {
                var (id, label) = people[k];
                var link = new HyperlinkButton
                {
                    Content = new TextBlock { Text = k < people.Count - 1 ? label + L("、") : label, FontSize = 12 },
                    Padding = new Thickness(0),
                    Foreground = new Microsoft.UI.Xaml.Media.SolidColorBrush(Microsoft.UI.Colors.White),
                };
                ToolTipService.SetToolTip(link, L("查看全部照片"));
                link.Click += (_, _) => ShowPersonRequested?.Invoke(this, id);
                PeopleLinks.Children.Add(link);
            }
            PeopleRow.Visibility = Visibility.Visible;
        }
        catch (Exception ex) { App.LogCrash("大图：人物", ex); }
    }

    private void Prev_Click(object sender, RoutedEventArgs e) { Go(-1); Focus(FocusState.Programmatic); }
    private void Next_Click(object sender, RoutedEventArgs e) { Go(1); Focus(FocusState.Programmatic); }

    // ---------------- 信息 ----------------


    private void UpdateInfo(int i)
    {
        var p = _index.Photos[i];
        var d = p.TakenAt;
        DateText.Text = LocDate.Format(d, DateStyle.DateTimeWeekday);
        bool swap = p.Orientation is >= 5 and <= 8;
        SetDetailText(i, (uint)(swap ? p.Height : p.Width), (uint)(swap ? p.Width : p.Height));
        CounterText.Text = string.Create(Loc.Culture, $"{i + 1:N0} / {_index.Count:N0}");
        // 拍摄地点（有地名、在图库里的照片才显示；点了在地图上看）
        var place = _index.PlaceOf(p);
        bool showPlace = place is not null && ShowOnMapRequested is not null && !Core.Timeline.FolderView.IsLoose(p) && !IsTrashMode;
        PlaceText.Text = place ?? "";
        PlaceButton.Visibility = showPlace ? Visibility.Visible : Visibility.Collapsed;
        // 只有图库里的照片能改日期（看图模式打开的文件、最近删除里的不行）
        bool canAdjust = AdjustDateRequested is not null && !Core.Timeline.FolderView.IsLoose(p) && !IsTrashMode;
        DateButton.IsHitTestVisible = canAdjust;
        ToolTipService.SetToolTip(DateButton, canAdjust ? L("调整日期和时间") : null);
        bool canLocate = AdjustLocationRequested is not null && !Core.Timeline.FolderView.IsLoose(p) && !IsTrashMode;
        EditPlaceButton.Visibility = canLocate && place is not null ? Visibility.Visible : Visibility.Collapsed;
        AddPlaceButton.Visibility = canLocate && place is null ? Visibility.Visible : Visibility.Collapsed;
        // 地名菜单：改地名、调整位置只给图库里的照片
        bool canRename = RenamePlaceRequested is not null && !Core.Timeline.FolderView.IsLoose(p) && !IsTrashMode;
        PlaceRenameItem.Visibility = canRename ? Visibility.Visible : Visibility.Collapsed;
        PlaceLocateItem.Visibility = canLocate ? Visibility.Visible : Visibility.Collapsed;
        PlaceMapItem.Visibility = AppPurpose.IsFull ? Visibility.Visible : Visibility.Collapsed;
        bool custom = _index.PlaceNames is Core.Geo.PlaceNameTable table && table.IsCustom(p.PlaceId);
        if (AppPurpose.IsSimple) ToolTipService.SetToolTip(PlaceButton, canRename ? L("修改地名") : null);
        else ToolTipService.SetToolTip(PlaceButton, custom ? L("已修改的地名 · 在地图上查看、修改地名")
            : canRename ? L("在地图上查看、修改地名") : L("在地图上查看"));
        EditButton.Visibility = p.IsVideo && Core.Timeline.FolderView.IsLoose(p) ? Visibility.Collapsed : Visibility.Visible;
        ExportButton.Visibility = p.IsVideo && Core.Timeline.FolderView.IsLoose(p) ? Visibility.Collapsed : Visibility.Visible;
        SetEditedState(p.IsEdited);
        bool loose = Core.Timeline.FolderView.IsLoose(p);
        FavoriteButton.Visibility = loose ? Visibility.Collapsed : Visibility.Visible;
        AddToLibraryButton.Visibility = loose && AddToLibrary is not null ? Visibility.Visible : Visibility.Collapsed;
        UpdateFavoriteButton();
        UpdateLibraryButtons(p);
        PrevButton.Visibility = i > 0 ? Visibility.Visible : Visibility.Collapsed;
        NextButton.Visibility = i < _index.Count - 1 ? Visibility.Visible : Visibility.Collapsed;
        UpdatePeople(p);
    }

    /// <summary>文件名 · 时长 · 尺寸 · 大小。编辑过的照片显示编辑后（裁剪后）的尺寸。</summary>
    private void SetDetailText(int i, uint w, uint h)
    {
        var p = _index.Photos[i];
        var size = w > 0 && h > 0 ? $"  ·  {w} × {h}" : "";
        var duration = p.IsVideo && p.ShownDurationMs > 0 ? $"  ·  {Timeline.PhotoCell.FormatDuration(p.ShownDurationMs)}" : "";
        // RAW+JPEG 显示的是 JPEG，旁边还藏着 RAW（docs/design/raw.md）
        Core.SupportedFormats.TryGetFormat(Path.GetFileName(p.RelativePath), out var format);
        var pair = p.HasRaw && !Core.SupportedFormats.IsRaw(format) ? $"  ·  RAW+{(format == "jpg" ? "JPEG" : format.ToUpperInvariant())}" : "";
        DetailText.Text = $"{Path.GetFileName(p.RelativePath)}{pair}{duration}{size}  ·  {p.FileSize / 1048576.0:F1} MB";
    }

    // ---------------- 缓存 ----------------

    private void Remember(long id, Decoded d)
    {
        if (_cache.Remove(id, out var old) && !ReferenceEquals(old, d)) old.Bitmap.Dispose();
        _lru.Remove(id);
        _cache[id] = d;
        _lru.AddFirst(id);
        while (_lru.Count > CacheCapacity && _lru.Last is { } last)
        {
            _lru.RemoveLast();
            if (_cache.Remove(last.Value, out var evicted)) evicted.Bitmap.Dispose();
        }
    }

    private void Touch(long id)
    {
        _lru.Remove(id);
        _lru.AddFirst(id);
    }

    private void ClearCache()
    {
        foreach (var d in _cache.Values) d.Bitmap.Dispose();
        _cache.Clear();
        _lru.Clear();
    }
}
