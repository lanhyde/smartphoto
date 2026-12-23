using System;
using System.Collections.Generic;
using System.Numerics;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.Graphics.Canvas;
using Microsoft.Graphics.Canvas.Effects;
using Microsoft.Graphics.Canvas.UI;
using Microsoft.Graphics.Canvas.UI.Xaml;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Controls.Primitives;
using Microsoft.UI.Xaml.Input;
using Microsoft.UI.Xaml.Media;
using Microsoft.UI.Xaml.Media.Imaging;
using SmartPhoto.Core.Editing;
using SmartPhoto.Imaging;
using Windows.Foundation;
using Windows.Graphics.DirectX;
using Windows.Graphics.Imaging;
using Windows.System;
using Windows.UI;

namespace SmartPhoto.Controls.Editor;

/// <summary>
/// 照片编辑器。只改"配方"，原图永远不动；「完成」时把配方交给外面保存，「取消」丢掉，「复原」= 空配方。
///
/// 预览：照片按屏幕大小解码一次（留出裁剪放大的余量），之后每次改参数只是重建 Win2D 效果链、在 GPU 上重画，
/// 拖滑块是实时的。效果链和缩略图/导出用的是同一个 <see cref="EditPipeline"/>，看到的就是存下来的。
///
/// 裁剪模式下预览显示整个"框"（不裁），裁剪框画在上面，可以拖四角、四边或整体移动；
/// 选了比例时按比例约束。其它模式显示裁剪后的结果。
/// </summary>
public sealed partial class PhotoEditor : UserControl
{
    private const double PreviewPadding = 28;          // 预览四周留白（逻辑像素），裁剪框的把手要能点到
    private const double HandleHit = 22;        // 角把手的点击范围
    private const double EdgeHit = 14;          // 边的点击范围
    private const long PreviewMaxPixels = 24_000_000;

    private EditRecipe _recipe = EditRecipe.Identity;
    private bool _openedWithRetouch;
    private SourceSlot? _still;                 // 原照片（按屏幕大小解码）
    private CancellationTokenSource? _loadCts;
    private bool _comparing;
    private bool _syncing;                      // 用代码设置控件值时，不要当成用户操作
    private Rect _fit;                          // 预览画面在控件里的位置（逻辑像素）

    private enum Mode { Adjust, Filter, Crop, Retouch, Live, Clip }
    private Mode _mode = Mode.Adjust;

    /// <summary>「完成」：参数是要保存的配方（可能是空配方，表示复原）。</summary>
    public event EventHandler<EditRecipe>? Saved;
    public event EventHandler? Cancelled;

    public bool IsOpen => Visibility == Visibility.Visible;

    public PhotoEditor()
    {
        InitializeComponent();
        Visibility = Visibility.Collapsed;
        BuildAdjustRows();
        BuildAspectButtons();
        // Button 自己会处理按下事件，要收"已处理"的事件才能做"按住"
        CompareButton.AddHandler(PointerPressedEvent, new PointerEventHandler((_, _) => SetComparing(true)), handledEventsToo: true);
        CompareButton.AddHandler(PointerReleasedEvent, new PointerEventHandler((_, _) => SetComparing(false)), handledEventsToo: true);
        CompareButton.AddHandler(PointerCaptureLostEvent, new PointerEventHandler((_, _) => SetComparing(false)), handledEventsToo: true);
        CompareButton.PointerExited += (_, _) => SetComparing(false);
        Preview.PointerExited += (_, _) => RetouchPointerExited();
        BrushSizeText.Text = $"{BrushSlider.Value:0.#}%";
        RetouchService.ModelChanged += OnRetouchModelChanged;
        ColorizeService.ModelChanged += OnColorizeModelChanged;
        Unloaded += (_, _) =>
        {
            RetouchService.ModelChanged -= OnRetouchModelChanged;
            ColorizeService.ModelChanged -= OnColorizeModelChanged;
            Preview.RemoveFromVisualTree();
        };
    }

    // ---------------- 打开 / 关闭 ----------------

    /// <param name="maxSide">预览解码的长边上限（像素），一般取屏幕长边的 1.5 倍左右。</param>
    /// <param name="liveVideoPath">实况照片的视频（不是实况照片为 null）：有的话多一个「实况」页，可以挑一帧当主照片。</param>
    /// <param name="textLength">照片里认出来的文字有多少个字（满是文字的黑白照片不提示上色）。</param>
    /// <param name="faces">人脸框（相对转正后整张照片的 0..1），自动增强按人脸定明暗用；没有就空。</param>
    public async Task OpenAsync(string path, string? liveVideoPath, string title, EditRecipe? recipe, double maxSide, int textLength = 0,
        IReadOnlyList<(double X, double Y, double W, double H)>? faces = null)
    {
        _loadCts?.Cancel();
        var cts = new CancellationTokenSource();
        _loadCts = cts;
        CloseVideo();

        _recipe = (recipe ?? EditRecipe.Identity).Normalized();
        _openedWithRetouch = !_recipe.Retouch.IsIdentity;
        ClearHistory();
        _lockRatio = null;
        _comparing = false;
        TitleText.Text = title;
        SetMode(Mode.Adjust);
        Tabs.SelectedItem = AdjustTab;
        ClearSource();
        ResetLive(liveVideoPath, maxSide);
        ResetRetouch(path);
        ResetColorize(textLength);
        ResetHsl();
        ResetAuto(faces);
        SyncControls();
        ErrorText.Visibility = Visibility.Collapsed;
        DoneButton.IsEnabled = false;
        Visibility = Visibility.Visible;
        Focus(FocusState.Programmatic);

        LoadingRing.IsActive = true;
        try
        {
            var (bmp, fullW, fullH) = await Task.Run(() => WicDecoding.DecodeToFitAsync(path, maxSide, maxSide, PreviewMaxPixels, cts.Token));
            if (cts.IsCancellationRequested) { bmp.Dispose(); return; }
            _stillFullW = _photoW = fullW;
            _stillFullH = _photoH = fullH;
            _still = new SourceSlot(-1, bmp);
            _still.Upload(Preview.Device);
            AnalyzeTint(_still);
            // 之前选过视频帧当主照片：把那一帧也取出来
            if (_recipe.KeyFrameMs is { } km && _livePath is not null)
                _keyFrame = await LoadFrameAsync(km, cts.Token);
            // 长曝光：叠好的图（缓存里有就很快）
            _ = EnsureLongExposureLoadedAsync();
            if (cts.IsCancellationRequested) return;
            DoneButton.IsEnabled = true;
            UpdateLiveStatus();
            EnsureRetouch();
            EnsureColorize();
            Preview.Invalidate();
        }
        catch (OperationCanceledException) { }
        catch (Exception ex)
        {
            ErrorText.Text = L($"无法打开此照片\n{ex.Message}");
            ErrorText.Visibility = Visibility.Visible;
        }
        finally
        {
            if (_loadCts == cts) LoadingRing.IsActive = false;
        }
    }

    public void Close()
    {
        _loadCts?.Cancel();
        Visibility = Visibility.Collapsed;
        CloseVideo();
        ClearSource();
        ResetLive(null, 0);
        DisposeRetouch();
        DisposeColorize();
        ClearFilterPreviews();
        _previewTarget?.Dispose();
        _previewTarget = null;
    }

    private void ClearSource()
    {
        _still?.Dispose();
        _still = null;
        Preview.Invalidate();
    }

    /// <summary>一张源图：像素留在内存里（显卡设备丢失时重新上传），外加上传到 GPU 的位图。</summary>
    private sealed partial class SourceSlot(int ms, SoftwareBitmap pixels) : IDisposable
    {
        /// <summary>视频帧的时间（毫秒）；原照片为 -1。</summary>
        public int Ms { get; } = ms;
        public SoftwareBitmap Pixels { get; } = pixels;
        public CanvasBitmap? Bitmap { get; private set; }
        public double Width => Pixels.PixelWidth;
        public double Height => Pixels.PixelHeight;

        public void Upload(CanvasDevice? device)
        {
            Bitmap?.Dispose();
            Bitmap = device is null ? null : EditPipeline.ToCanvasBitmap(device, Pixels);
        }

        public void Dispose()
        {
            Bitmap?.Dispose();
            Bitmap = null;
            Pixels.Dispose();
        }
    }

    /// <summary>
    /// 现在预览用哪张源图：按住看原图 → 原照片；实况页里正在挑的帧 → 那一帧；
    /// 配方选了视频帧且已经取到 → 那一帧；否则原照片。
    /// </summary>
    private SourceSlot? Active
    {
        get
        {
            if (_comparing) return _still;
            // 长曝光：源图是叠好的图（挑主照片那一块变灰，不会有正在挑的帧）
            if (_recipe.LiveEffect == LiveEffect.LongExposure && _longExposure is { } le) return le;
            if (_mode == Mode.Live && _candidate is not null) return _candidate;
            if (_recipe.KeyFrameMs is { } km && _keyFrame is { } kf && kf.Ms == km) return kf;
            return StillForPreview;
        }
    }

    private void Preview_CreateResources(CanvasControl sender, CanvasCreateResourcesEventArgs args)
    {
        // 第一次创建或显卡设备丢失后重建：位图属于旧设备，要重新上传
        foreach (var slot in new[] { _still, _keyFrame, _candidate, _retouched, _colorized, _longExposure })
            if (slot is not null && (args.Reason != CanvasCreateResourcesReason.FirstTime || slot.Bitmap is null)) slot.Upload(sender.Device);
        if (_isVideo && args.Reason != CanvasCreateResourcesReason.FirstTime) CreateVideoFrame(sender.Device);
    }

    private void Cancel_Click(object sender, RoutedEventArgs e) => Cancelled?.Invoke(this, EventArgs.Empty);

    private void Done_Click(object sender, RoutedEventArgs e)
    {
        if (!DoneButton.IsEnabled) return;
        var saved = _recipe.Normalized();
        // 不要修补了：补丁缓存用不上了（docs/design/retouch.md 4.2）
        if (saved.Retouch.IsIdentity && _photoPath is not null && _openedWithRetouch) RetouchService.ForgetPhoto(_photoPath);
        // 去掉了上色：颜色图也用不上了（docs/design/colorize.md 第 6 节）
        if (saved.Colorize.IsIdentity && _photoPath is not null && _openedWithColorize) ColorizeService.ForgetPhoto(_photoPath);
        Saved?.Invoke(this, saved);
    }

    private void Revert_Click(object sender, RoutedEventArgs e)
    {
        Apply(null, EditRecipe.Identity);
        _lockRatio = null;
        SyncControls();
        UpdateLiveStatus();
        Changed();
    }

    private void OnKeyDown(object sender, KeyRoutedEventArgs e)
    {
        bool ctrl = Microsoft.UI.Input.InputKeyboardSource.GetKeyStateForCurrentThread(VirtualKey.Control)
            .HasFlag(Windows.UI.Core.CoreVirtualKeyStates.Down);
        bool shift = Microsoft.UI.Input.InputKeyboardSource.GetKeyStateForCurrentThread(VirtualKey.Shift)
            .HasFlag(Windows.UI.Core.CoreVirtualKeyStates.Down);
        if (ctrl && e.Key == VirtualKey.Z && !shift) { Undo(); e.Handled = true; }
        else if (ctrl && (e.Key == VirtualKey.Y || (e.Key == VirtualKey.Z && shift))) { Redo(); e.Handled = true; }
        else if (!ctrl && e.OriginalSource is not TextBox && HandleVideoKey(e.Key)) e.Handled = true;
        else if (e.Key == VirtualKey.Escape) { Cancelled?.Invoke(this, EventArgs.Empty); e.Handled = true; }
        else if (e.Key == VirtualKey.Enter && e.OriginalSource is not TextBox) { Done_Click(this, new RoutedEventArgs()); e.Handled = true; }
    }

    private void SetComparing(bool on)
    {
        if (_comparing == on) return;
        _comparing = on;
        Preview.Invalidate();
    }

    /// <summary>配方变了：重画，更新「复原」按钮。</summary>
    private void Changed()
    {
        RevertButton.IsEnabled = !_recipe.Normalized().IsIdentity;
        AutoStatusText.Visibility = Visibility.Collapsed;
        UpdateHistoryButtons();
        EnsureRetouch();
        EnsureColorize();
        ScheduleFullColorTable();
        Preview.Invalidate();
    }

    // ---------------- 模式 ----------------

    private void Tabs_SelectionChanged(SelectorBar sender, SelectorBarSelectionChangedEventArgs args)
    {
        var item = sender.SelectedItem;
        SetMode(item == FilterTab ? Mode.Filter : item == CropTab ? Mode.Crop : item == RetouchTab ? Mode.Retouch
            : item == LiveTab ? Mode.Live : item == ClipTab ? Mode.Clip : Mode.Adjust);
    }

    private void SetMode(Mode mode)
    {
        if (_mode == Mode.Live && mode != Mode.Live) LeaveLive();
        _mode = mode;
        LivePanel.Visibility = mode == Mode.Live ? Visibility.Visible : Visibility.Collapsed;
        if (mode == Mode.Live) EnterLive();
        AdjustPanel.Visibility = mode == Mode.Adjust ? Visibility.Visible : Visibility.Collapsed;
        ClipPanel.Visibility = mode == Mode.Clip ? Visibility.Visible : Visibility.Collapsed;
        FilterPanel.Visibility = mode == Mode.Filter ? Visibility.Visible : Visibility.Collapsed;
        CropPanel.Visibility = mode == Mode.Crop ? Visibility.Visible : Visibility.Collapsed;
        RetouchPanel.Visibility = mode == Mode.Retouch ? Visibility.Visible : Visibility.Collapsed;
        if (mode != Mode.Retouch) _hover = null;
        UpdateRetouchUi();
        if (mode == Mode.Filter) RefreshFilterPreviews();
        Preview.Invalidate();
    }

    // ---------------- 预览 ----------------

    private void Preview_DrawCore(CanvasControl sender, CanvasDrawEventArgs args)
    {
        _fit = default;
        if (Active is not { Bitmap: { } still } active) return;
        var source = VideoSourceFor(sender) ?? still;   // 视频：播放器的当前帧（和 _still 一样大）
        double srcW = active.Width, srcH = active.Height;
        var ds = args.DrawingSession;
        bool cropMode = _mode == Mode.Crop && !_comparing;
        bool fullFrame = (_mode == Mode.Crop || _mode == Mode.Retouch) && !_comparing;   // 修补页也显示整个框
        // 按住看原图：原样（转正后的）整张
        var recipe = _comparing ? EditRecipe.Identity : _recipe;

        var size = EditPipeline.OutputSize(srcW, srcH, recipe.Geometry, applyCrop: !fullFrame);
        double cw = sender.ActualWidth, ch = sender.ActualHeight;
        double f = Math.Min((cw - 2 * PreviewPadding) / size.Width, (ch - 2 * PreviewPadding) / size.Height);
        if (f <= 0 || double.IsNaN(f)) return;
        double w = size.Width * f, h = size.Height * f;
        _fit = new Rect((cw - w) / 2, (ch - h) / 2, w, h);
        SetPreviewMapping(srcW, srcH, recipe.Geometry, !fullFrame, f);

        // 效果链按物理像素渲染到一张 96 DPI 的离屏图上，再贴到预览区域（逻辑像素）：
        // 和缩略图/导出走完全一样的路径（效果链里 1 单位 = 1 像素），高 DPI 屏上也清晰，不受控件 DPI 换算影响。
        double rs = sender.Dpi / 96.0;
        // 修补页涂的时候每动一下都要重画红色：画面本身没变就不重新跑效果链
        bool fastTable = FastTableFor(sender.Device, recipe.Adjust);
        var key = (recipe, source, fullFrame, f * rs, fastTable);
        CanvasRenderTarget target;
        Size px;
        if (_mode == Mode.Retouch && _previewKey is { } k && k.Equals(key) && _previewTarget is { } cached && cached.Device == sender.Device)
        {
            target = cached;
            px = new Size(target.SizeInPixels.Width, target.SizeInPixels.Height);
        }
        else
        {
            var effect = EditPipeline.Build(source, srcW, srcH, recipe, applyCrop: !fullFrame, f * rs, out px, sender.Device, fastTable);
            target = EnsurePreviewTarget(sender, (int)px.Width, (int)px.Height);
            using (var tds = target.CreateDrawingSession())
            {
                tds.Clear(Microsoft.UI.Colors.Transparent);
                tds.DrawImage(effect);
            }
            (effect as IDisposable)?.Dispose();
            _previewKey = key;
            UpdateHistogram(target);   // 「按住看原图」时就是原图的直方图
        }
        ds.DrawImage(target, _fit, new Rect(0, 0, px.Width, px.Height), 1f, CanvasImageInterpolation.Linear);

        if (cropMode) DrawCropOverlay(ds);
        if (_mode == Mode.Retouch && !_comparing) DrawRetouchOverlay(ds);
    }

    private CanvasRenderTarget? _previewTarget;
    private (EditRecipe, CanvasBitmap, bool, double, bool)? _previewKey;

    /// <summary>离屏图尺寸不变就复用（拖滑块时每帧都画）。</summary>
    private CanvasRenderTarget EnsurePreviewTarget(CanvasControl sender, int w, int h)
    {
        w = Math.Max(1, w);
        h = Math.Max(1, h);
        if (_previewTarget is { } t && t.Device == sender.Device && t.SizeInPixels.Width == w && t.SizeInPixels.Height == h)
            return t;
        _previewTarget?.Dispose();
        _previewTarget = new CanvasRenderTarget(sender.Device, w, h, 96f, DirectXPixelFormat.B8G8R8A8UIntNormalized, CanvasAlphaMode.Premultiplied);
        return _previewTarget;
    }

    private Rect CropRectOnScreen(CropRect c) =>
        new(_fit.X + c.X * _fit.Width, _fit.Y + c.Y * _fit.Height, c.Width * _fit.Width, c.Height * _fit.Height);

    private void DrawCropOverlay(CanvasDrawingSession ds)
    {
        var r = CropRectOnScreen(_recipe.Geometry.Crop);
        var dim = Color.FromArgb(170, 11, 11, 11);
        // 框外压暗（四块）
        ds.FillRectangle(new Rect(_fit.X, _fit.Y, _fit.Width, r.Y - _fit.Y), dim);
        ds.FillRectangle(new Rect(_fit.X, r.Bottom, _fit.Width, _fit.Bottom - r.Bottom), dim);
        ds.FillRectangle(new Rect(_fit.X, r.Y, r.X - _fit.X, r.Height), dim);
        ds.FillRectangle(new Rect(r.Right, r.Y, _fit.Right - r.Right, r.Height), dim);

        // 三分线（拖动时更明显）
        var grid = Color.FromArgb((byte)(_drag is null ? 70 : 140), 255, 255, 255);
        for (int i = 1; i <= 2; i++)
        {
            float x = (float)(r.X + r.Width * i / 3), y = (float)(r.Y + r.Height * i / 3);
            ds.DrawLine(x, (float)r.Y, x, (float)r.Bottom, grid, 1);
            ds.DrawLine((float)r.X, y, (float)r.Right, y, grid, 1);
        }
        ds.DrawRectangle(r, Microsoft.UI.Colors.White, 1.5f);

        // 四角的 L 形把手
        float len = (float)Math.Min(22, Math.Min(r.Width, r.Height) / 2), t = 4;
        foreach (var (cx, cy, sx, sy) in new[] { (r.X, r.Y, 1, 1), (r.Right, r.Y, -1, 1), (r.X, r.Bottom, 1, -1), (r.Right, r.Bottom, -1, -1) })
        {
            float x = (float)cx, y = (float)cy;
            ds.FillRectangle(sx > 0 ? x - t / 2 : x - len + t / 2, sy > 0 ? y - t / 2 : y - t / 2, len, t, Microsoft.UI.Colors.White);
            ds.FillRectangle(sx > 0 ? x - t / 2 : x - t / 2, sy > 0 ? y - t / 2 : y - len + t / 2, t, len, Microsoft.UI.Colors.White);
        }
    }

    // ---------------- 调整 ----------------

    private sealed record AdjustRow(string Name, Func<Adjustments, double> Get, Func<Adjustments, double, Adjustments> Set, bool Signed)
    {
        public Slider Slider { get; } = new() { StepFrequency = 1, IsThumbToolTipEnabled = false };
        public TextBlock ValueText { get; } = new() { HorizontalAlignment = HorizontalAlignment.Right, FontSize = 13, Foreground = new SolidColorBrush(Color.FromArgb(255, 0xB0, 0xB0, 0xB0)) };
    }

    private readonly List<AdjustRow> _adjustRows = [];

    private void BuildAdjustRows()
    {
        StackPanel? vibrancePanel = null;
        _adjustRows.AddRange(
        [
            new(L("曝光"), a => a.Exposure, (a, v) => a with { Exposure = v }, true),
            new(L("亮度"), a => a.Brightness, (a, v) => a with { Brightness = v }, true),
            new(L("高光"), a => a.Highlights, (a, v) => a with { Highlights = v }, true),
            new(L("阴影"), a => a.Shadows, (a, v) => a with { Shadows = v }, true),
            new(L("对比度"), a => a.Contrast, (a, v) => a with { Contrast = v }, true),
            new(L("饱和度"), a => a.Saturation, (a, v) => a with { Saturation = v }, true),
            new(L("自然饱和度"), a => a.Vibrance, (a, v) => a with { Vibrance = v }, true),
            new(L("色温"), a => a.Warmth, (a, v) => a with { Warmth = v }, true),
            new(L("色调"), a => a.Tint, (a, v) => a with { Tint = v }, true),
            new(L("锐度"), a => a.Sharpness, (a, v) => a with { Sharpness = v }, false),
            new(L("晕影"), a => a.Vignette, (a, v) => a with { Vignette = v }, true),
        ]);

        foreach (var row in _adjustRows)
        {
            row.Slider.Minimum = row.Signed ? -100 : 0;
            row.Slider.Maximum = 100;
            row.Slider.ValueChanged += (_, e) =>
            {
                row.ValueText.Text = FormatValue(e.NewValue);
                if (_syncing) return;
                Apply("adjust:" + row.Name, _recipe with { Adjust = WithSkinDefault(_recipe.Adjust, row.Set(_recipe.Adjust, e.NewValue / 100)) });
                Changed();
                UpdateBandMarks();
            };
            var label = new TextBlock { Text = row.Name, FontSize = 13 };
            ToolTipService.SetToolTip(label, L("双击重置"));
            label.DoubleTapped += (_, _) => row.Slider.Value = 0;
            var head = new Grid();
            head.Children.Add(label);
            head.Children.Add(row.ValueText);
            var panel = new StackPanel();
            panel.Children.Add(head);
            panel.Children.Add(row.Slider);
            AdjustPanel.Children.Add(panel);
            if (row.Name == L("自然饱和度")) vibrancePanel = panel;
        }
        BuildHslSection(vibrancePanel!);
    }

    private static string FormatValue(double v) => Math.Abs(v) < 0.5 ? "0" : v.ToString("+0;-0");

    /// <summary>把控件的值设成当前配方（打开、复原、旋转之后）。</summary>
    private void SyncControls()
    {
        _syncing = true;
        try
        {
            foreach (var row in _adjustRows)
            {
                row.Slider.Value = Math.Round(row.Get(_recipe.Adjust) * 100);
                row.ValueText.Text = FormatValue(row.Slider.Value);
            }
            FilterIntensity.Value = Math.Round(_recipe.Filter.Intensity * 100);
            FilterIntensityText.Text = $"{FilterIntensity.Value:0}";
            FilterIntensityRow.Visibility = _recipe.Filter.Name is null ? Visibility.Collapsed : Visibility.Visible;
            UpdateFilterSelection();
            UpdateMissingLut();
            StraightenSlider.Value = _recipe.Geometry.Straighten;
            StraightenText.Text = $"{_recipe.Geometry.Straighten:0.0}°";
            UpdateAspectSelection();
        }
        finally
        {
            _syncing = false;
        }
        RevertButton.IsEnabled = !_recipe.Normalized().IsIdentity;
        SyncClip();
        UpdateColorizeUi();
        SyncHsl();
    }

    // ---------------- 滤镜 ----------------

    private readonly List<(string? Id, ToggleButton Button, Image Image)> _filterButtons = [];

    private void EnsureFilterButtons()
    {
        if (_filterButtons.Count > 0) return;
        var all = new List<(string? Id, string Name)> { (null, L("原片")) };
        foreach (var f in Filters.All) all.Add((f.Id, f.Name));
        foreach (var (id, name) in all)
            FilterGrid.Children.Add(MakeFilterButton(id, name));
        RebuildLutButtons();
    }

    /// <summary>一个滤镜的按钮：小样 + 名字；点了套上（强度沿用现在的）。内置滤镜和导入的 LUT 共用。</summary>
    private ToggleButton MakeFilterButton(string? id, string name)
    {
        var image = new Image { Width = 80, Height = 80, Stretch = Stretch.UniformToFill };
        var panel = new StackPanel { Spacing = 4 };
        panel.Children.Add(new Border { CornerRadius = new CornerRadius(4), Child = image, Background = new SolidColorBrush(Color.FromArgb(255, 40, 40, 40)) });
        panel.Children.Add(new TextBlock { Text = name, FontSize = 12, HorizontalAlignment = HorizontalAlignment.Center, TextTrimming = TextTrimming.CharacterEllipsis, MaxWidth = 84 });
        var button = new ToggleButton { Content = panel, Padding = new Thickness(2), Margin = new Thickness(2), Background = new SolidColorBrush(Microsoft.UI.Colors.Transparent), BorderThickness = new Thickness(0) };
        ToolTipService.SetToolTip(button, name);
        button.Click += (_, _) =>
        {
            Apply(null, _recipe with { Filter = id is null ? new FilterSettings() : new FilterSettings { Name = id, Intensity = _recipe.Filter.Name is null ? 1 : _recipe.Filter.Intensity } });
            SyncControls();
            Changed();
        };
        _filterButtons.Add((id, button, image));
        return button;
    }

    private void UpdateFilterSelection()
    {
        foreach (var (id, button, _) in _filterButtons) button.IsChecked = id == _recipe.Filter.Name;
    }

    /// <summary>每个滤镜的小样：用当前的裁剪和调节，再套上这个滤镜。</summary>
    private void RefreshFilterPreviews()
    {
        EnsureFilterButtons();
        UpdateFilterSelection();
        if (Active is not { Bitmap: { } source } active) return;
        double srcW = active.Width, srcH = active.Height;
        try
        {
            var device = CanvasDevice.GetSharedDevice();
            var size = EditPipeline.OutputSize(srcW, srcH, _recipe.Geometry, applyCrop: true);
            double scale = 160 / Math.Min(size.Width, size.Height);
            foreach (var (id, _, image) in _filterButtons)
            {
                var r = _recipe with { Filter = id is null ? new FilterSettings() : new FilterSettings { Name = id, Intensity = 1 } };
                var effect = EditPipeline.Build(source, srcW, srcH, r, applyCrop: true, scale, out var outSize);
                using var target = new CanvasRenderTarget(device, (float)outSize.Width, (float)outSize.Height, 96f,
                    DirectXPixelFormat.B8G8R8A8UIntNormalized, CanvasAlphaMode.Premultiplied);
                using (var ds = target.CreateDrawingSession()) ds.DrawImage(effect);
                (effect as IDisposable)?.Dispose();
                var bmp = SoftwareBitmap.CreateCopyFromBuffer(target.GetPixelBytes().AsBufferCompat(), BitmapPixelFormat.Bgra8,
                    (int)outSize.Width, (int)outSize.Height, BitmapAlphaMode.Premultiplied);
                var src = new SoftwareBitmapSource();
                _ = SetPreviewAsync(image, src, bmp);
            }
        }
        catch (Exception) { /* 小样失败不影响编辑 */ }
    }

    private static async Task SetPreviewAsync(Image image, SoftwareBitmapSource src, SoftwareBitmap bmp)
    {
        using (bmp) await src.SetBitmapAsync(bmp);
        image.Source = src;
    }

    private void ClearFilterPreviews()
    {
        foreach (var (_, _, image) in _filterButtons) image.Source = null;
    }

    private void FilterIntensity_ValueChanged(object sender, RangeBaseValueChangedEventArgs e)
    {
        FilterIntensityText.Text = $"{e.NewValue:0}";
        if (_syncing || _recipe.Filter.Name is null) return;
        Apply("filter-intensity", _recipe with { Filter = _recipe.Filter with { Intensity = e.NewValue / 100 } });
        Changed();
    }

    // ---------------- 裁剪：旋转、翻转、拉直、比例 ----------------

    /// <summary>锁定的比例（输出画面的宽/高）。null = 自由。</summary>
    private double? _lockRatio;
    private readonly List<(string Name, Func<double?> Ratio, ToggleButton Button)> _aspectButtons = [];

    private void BuildAspectButtons()
    {
        var items = new (string, Func<double?>)[]
        {
            (L("自由"), () => null),
            (L("原始"), () => FrameAspect()),
            (L("正方形"), () => 1),
            ("16:9", () => 16 / 9.0),
            ("4:3", () => 4 / 3.0),
            ("3:2", () => 3 / 2.0),
            ("9:16", () => 9 / 16.0),
            ("3:4", () => 3 / 4.0),
            ("2:3", () => 2 / 3.0),
        };
        foreach (var (name, ratio) in items)
        {
            var b = new ToggleButton { Content = name, HorizontalAlignment = HorizontalAlignment.Stretch, Margin = new Thickness(2), FontSize = 12 };
            b.Click += (_, _) => SetAspect(ratio());
            AspectGrid.Children.Add(b);
            _aspectButtons.Add((name, ratio, b));
        }
    }

    private void UpdateAspectSelection()
    {
        bool matched = false;
        foreach (var (name, ratio, b) in _aspectButtons)
        {
            var r = ratio();
            bool on = !matched && (r is null ? _lockRatio is null : _lockRatio is { } l && Math.Abs(l - r.Value) < 1e-3);
            b.IsChecked = on;
            matched |= on;
        }
    }

    /// <summary>"框"（转 90° 之后、不裁剪）的宽高比。</summary>
    private double FrameAspect()
    {
        if (Active is not { } a || a.Width <= 0) return 1;
        var f = EditPipeline.FrameSize(a.Width, a.Height, _recipe.Geometry);
        return f.Width / f.Height;
    }

    /// <summary>选比例：以当前裁剪框的中心为中心，取这个比例下能放进画面的最大框。</summary>
    private void SetAspect(double? ratio)
    {
        _lockRatio = ratio;
        if (ratio is { } r && Active is not null)
        {
            double rn = r / FrameAspect();   // 相对坐标里的宽高比
            var c = _recipe.Geometry.Crop;
            double cx = c.X + c.Width / 2, cy = c.Y + c.Height / 2;
            double w = 1, h = 1 / rn;
            if (h > 1) { h = 1; w = rn; }
            double x = Math.Clamp(cx - w / 2, 0, 1 - w), y = Math.Clamp(cy - h / 2, 0, 1 - h);
            SetCrop(new CropRect { X = x, Y = y, Width = w, Height = h }, record: true);
        }
        UpdateAspectSelection();
    }

    /// <param name="record">记进撤销历史。拖裁剪框时不逐帧记，按下到松开算一步（见 Preview_PointerReleased）。</param>
    private void SetCrop(CropRect c, bool record = false)
    {
        var next = _recipe with { Geometry = _recipe.Geometry with { Crop = c } };
        if (record) Apply(null, next); else _recipe = next;
        Changed();
    }

    private void RotateLeft_Click(object sender, RoutedEventArgs e)
    {
        // 逆时针 90° = 顺时针 270°；裁剪框跟着画面一起转
        var g = _recipe.Geometry;
        var crop = g.Crop.RotatedClockwise().RotatedClockwise().RotatedClockwise();
        Apply(null, _recipe with { Geometry = g with { QuarterTurns = (g.QuarterTurns + 3) % 4, Crop = crop } });
        if (_lockRatio is { } r) _lockRatio = 1 / r;
        SyncControls();
        Changed();
    }

    private void Flip_Click(object sender, RoutedEventArgs e)
    {
        // 镜像之后，原来往右歪的要往左扶正：拉直角度取反，画面看起来正好是原来的镜像
        var g = _recipe.Geometry;
        Apply(null, _recipe with { Geometry = g with { FlipHorizontal = !g.FlipHorizontal, Straighten = -g.Straighten, Crop = g.Crop.FlippedHorizontally() } });
        SyncControls();
        Changed();
    }

    private void ResetCrop_Click(object sender, RoutedEventArgs e)
    {
        Apply(null, _recipe with { Geometry = new GeometrySettings() });
        _lockRatio = null;
        SyncControls();
        Changed();
    }

    private void Straighten_ValueChanged(object sender, RangeBaseValueChangedEventArgs e)
    {
        StraightenText.Text = $"{e.NewValue:0.0}°";
        if (_syncing) return;
        Apply("straighten", _recipe with { Geometry = _recipe.Geometry with { Straighten = Math.Round(e.NewValue, 1) } });
        Changed();
    }

    private void StraightenLabel_DoubleTapped(object sender, DoubleTappedRoutedEventArgs e) => StraightenSlider.Value = 0;

    // ---------------- 裁剪框拖动 ----------------

    [Flags]
    private enum Edges { None = 0, Left = 1, Top = 2, Right = 4, Bottom = 8, Move = 16 }

    private sealed record DragState(Edges Edges, Point Start, CropRect StartCrop);
    private DragState? _drag;
    private EditRecipe? _dragBefore;

    private void Preview_PointerPressed(object sender, PointerRoutedEventArgs e)
    {
        // 预览本身不能获得焦点：点一下要把键盘焦点拿回编辑器，Enter（完成）/ Esc（取消）才有效
        Focus(FocusState.Pointer);
        if (RetouchPointerPressed(e)) { e.Handled = true; return; }
        if (_mode != Mode.Crop || _fit.Width <= 0) return;
        var p = e.GetCurrentPoint(Preview).Position;
        var r = CropRectOnScreen(_recipe.Geometry.Crop);
        var edges = HitTest(r, p);
        if (edges == Edges.None) return;
        _drag = new DragState(edges, p, _recipe.Geometry.Crop);
        _dragBefore = _recipe;
        Preview.CapturePointer(e.Pointer);
        e.Handled = true;
        Preview.Invalidate();
    }

    private static Edges HitTest(Rect r, Point p)
    {
        bool nearL = Math.Abs(p.X - r.Left) <= HandleHit, nearR = Math.Abs(p.X - r.Right) <= HandleHit;
        bool nearT = Math.Abs(p.Y - r.Top) <= HandleHit, nearB = Math.Abs(p.Y - r.Bottom) <= HandleHit;
        // 角优先
        if (nearL && nearT) return Edges.Left | Edges.Top;
        if (nearR && nearT) return Edges.Right | Edges.Top;
        if (nearL && nearB) return Edges.Left | Edges.Bottom;
        if (nearR && nearB) return Edges.Right | Edges.Bottom;
        bool inY = p.Y > r.Top && p.Y < r.Bottom, inX = p.X > r.Left && p.X < r.Right;
        if (inY && Math.Abs(p.X - r.Left) <= EdgeHit) return Edges.Left;
        if (inY && Math.Abs(p.X - r.Right) <= EdgeHit) return Edges.Right;
        if (inX && Math.Abs(p.Y - r.Top) <= EdgeHit) return Edges.Top;
        if (inX && Math.Abs(p.Y - r.Bottom) <= EdgeHit) return Edges.Bottom;
        return inX && inY ? Edges.Move : Edges.None;
    }

    private void Preview_PointerMoved(object sender, PointerRoutedEventArgs e)
    {
        if (RetouchPointerMoved(e)) { e.Handled = true; return; }
        if (_drag is not { } d) return;
        var p = e.GetCurrentPoint(Preview).Position;
        double dx = (p.X - d.Start.X) / _fit.Width, dy = (p.Y - d.Start.Y) / _fit.Height;
        SetCrop(Dragged(d.StartCrop, d.Edges, dx, dy));
        e.Handled = true;
    }

    private void Preview_PointerReleased(object sender, PointerRoutedEventArgs e)
    {
        if (RetouchPointerReleased()) return;
        if (_drag is null) return;
        _drag = null;
        // 一次拖动（按下到松开）算撤销历史里的一步
        if (_dragBefore is { } before && before != _recipe) PushHistory(before, null);
        _dragBefore = null;
        UpdateHistoryButtons();
        Preview.ReleasePointerCaptures();
        Preview.Invalidate();
    }

    /// <summary>按拖动量算新的裁剪框（相对坐标）。保证在画面内、不小于最小尺寸，锁定比例时保持比例。</summary>
    private CropRect Dragged(CropRect c, Edges edges, double dx, double dy)
    {
        // 最小：相对尺寸下限，且屏幕上至少 48 逻辑像素（把手还能点到）
        double minW = Math.Max(CropRect.MinSize, 48 / _fit.Width), minH = Math.Max(CropRect.MinSize, 48 / _fit.Height);

        if (edges == Edges.Move)
        {
            return c with { X = Math.Clamp(c.X + dx, 0, 1 - c.Width), Y = Math.Clamp(c.Y + dy, 0, 1 - c.Height) };
        }

        double l = c.X, t = c.Y, r = c.X + c.Width, b = c.Y + c.Height;
        if (edges.HasFlag(Edges.Left)) l = Math.Clamp(l + dx, 0, r - minW);
        if (edges.HasFlag(Edges.Right)) r = Math.Clamp(r + dx, l + minW, 1);
        if (edges.HasFlag(Edges.Top)) t = Math.Clamp(t + dy, 0, b - minH);
        if (edges.HasFlag(Edges.Bottom)) b = Math.Clamp(b + dy, t + minH, 1);

        if (_lockRatio is not { } ratio) return new CropRect { X = l, Y = t, Width = r - l, Height = b - t };

        double rn = ratio / FrameAspect();   // 相对坐标的宽/高
        double w = r - l, h = b - t;
        bool horizontal = edges.HasFlag(Edges.Left) || edges.HasFlag(Edges.Right);
        bool vertical = edges.HasFlag(Edges.Top) || edges.HasFlag(Edges.Bottom);
        if (horizontal && vertical) { if (w / rn > h) h = w / rn; else w = h * rn; }   // 角：以变化大的一边为准
        else if (horizontal) h = w / rn;
        else w = h * rn;

        // 固定的锚点：拖哪边，对边不动；只拖一条边时另一方向以中心为准
        double ax = edges.HasFlag(Edges.Left) ? c.X + c.Width : edges.HasFlag(Edges.Right) ? c.X : c.X + c.Width / 2;
        double ay = edges.HasFlag(Edges.Top) ? c.Y + c.Height : edges.HasFlag(Edges.Bottom) ? c.Y : c.Y + c.Height / 2;
        double maxW = edges.HasFlag(Edges.Left) ? ax : edges.HasFlag(Edges.Right) ? 1 - ax : 2 * Math.Min(ax, 1 - ax);
        double maxH = edges.HasFlag(Edges.Top) ? ay : edges.HasFlag(Edges.Bottom) ? 1 - ay : 2 * Math.Min(ay, 1 - ay);
        if (w > maxW) { w = maxW; h = w / rn; }
        if (h > maxH) { h = maxH; w = h * rn; }
        if (w < minW) { w = minW; h = w / rn; }
        if (h < minH) { h = minH; w = h * rn; }

        double x = edges.HasFlag(Edges.Left) ? ax - w : edges.HasFlag(Edges.Right) ? ax : ax - w / 2;
        double y = edges.HasFlag(Edges.Top) ? ay - h : edges.HasFlag(Edges.Bottom) ? ay : ay - h / 2;
        return new CropRect { X = Math.Clamp(x, 0, 1 - w), Y = Math.Clamp(y, 0, 1 - h), Width = Math.Min(w, 1), Height = Math.Min(h, 1) };
    }
}

internal static class BufferCompat
{
    public static Windows.Storage.Streams.IBuffer AsBufferCompat(this byte[] bytes) =>
        System.Runtime.InteropServices.WindowsRuntime.WindowsRuntimeBufferExtensions.AsBuffer(bytes);
}
