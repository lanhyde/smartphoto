using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Runtime.InteropServices.WindowsRuntime;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.UI.Input;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Input;
using Microsoft.UI.Xaml.Media;
using Microsoft.UI.Xaml.Media.Imaging;
using SmartPhoto.Core.Compare;
using SmartPhoto.Core.Duplicates;
using SmartPhoto.Core.Editing;
using SmartPhoto.Core.Thumbnails;
using SmartPhoto.Imaging;
using Windows.Foundation;
using Windows.Storage.Streams;
using Windows.System;

namespace SmartPhoto.Controls.Compare;

/// <summary>
/// 对比视图（docs/design/compare.md）：2–4 张并排，每格和大图一样（先屏幕尺寸，放大以后补解码原图，
/// 宿主是「适应格子」的大小、放大靠 ScrollViewer）。同步打开时，鼠标所在的那格（「当前」）一动，
/// 其他格按 <see cref="CompareSync"/> 换算跟到同一个相对位置、同样的原始像素倍数。
/// </summary>
public sealed partial class CompareView : UserControl
{
    private const double Gap = 8, InfoHeight = 40, FrameThickness = 2, NarrowCell = 240, PanSlop = 4;

    private readonly List<Cell> _cells = [];
    private Cell? _active;
    private CancellationTokenSource? _cts;

    private ThumbnailService? _thumbnails;
    private Func<long, EditRecipe?>? _recipeGetter;
    private Func<long, string?>? _liveResolver;
    private Func<IReadOnlyList<DuplicateCandidate>, CancellationToken, Task<IReadOnlyDictionary<long, double>>>? _sharpness;
    private IReadOnlyDictionary<long, double> _scores = new Dictionary<long, double>();

    /// <summary>组里全部的照片（重复项的组超过 4 张时底下一排可以换）；从图库打开时就是那几张。</summary>
    private readonly List<DuplicateCandidate> _pool = [];

    /// <summary>关掉了（Esc、关闭按钮、只剩一张）。</summary>
    public event EventHandler? Closed;

    /// <summary>收藏 / 取消收藏（和大图里的收藏同一个）。</summary>
    public Func<long, bool, Task>? FavoriteSetter { get; set; }

    /// <summary>
    /// 移到「最近删除」：这几张已经从格子里拿掉了（只剩一张时对比视图已经关了）。
    /// 外面负责删、提示和撤销；第二个参数是撤销时调的「回到删之前的样子」（照片恢复以后调）。
    /// </summary>
    public Func<IReadOnlyList<DuplicateCandidate>, Action, Task>? TrashPhotos { get; set; }

    public CompareView()
    {
        InitializeComponent();
        SyncToggle.Checked += (_, _) => SyncFrom(_active);
        // 格子里的照片、滚动区都不拿焦点：点了哪里都把焦点要回来，S、0、1–4、F、Delete 才有用
        AddHandler(PointerPressedEvent, new PointerEventHandler((_, _) => { if (IsOpen) Focus(FocusState.Programmatic); }), handledEventsToo: true);
    }

    public bool IsOpen => Visibility == Visibility.Visible;

    private bool IsSynced => SyncToggle.IsChecked == true;

    /// <param name="recipeGetter">读编辑配方（后台线程调用）。</param>
    /// <param name="liveResolver">实况视频路径（配方选了视频帧时用，后台线程调用）。</param>
    /// <param name="sharpness">每张的清晰度（还没算过的当场算）。</param>
    public void Initialize(ThumbnailService thumbnails, Func<long, EditRecipe?> recipeGetter, Func<long, string?> liveResolver,
        Func<IReadOnlyList<DuplicateCandidate>, CancellationToken, Task<IReadOnlyDictionary<long, double>>> sharpness)
    {
        _thumbnails = thumbnails;
        _recipeGetter = recipeGetter;
        _liveResolver = liveResolver;
        _sharpness = sharpness;
    }

    /// <summary>
    /// 对比这几张（照片，按给的顺序摆前 4 张）。<paramref name="pool"/>：重复项的整组（超过 4 张时底下一排缩略图点了可以换进来）。
    /// </summary>
    public void Open(IReadOnlyList<DuplicateCandidate> photos, IReadOnlyList<DuplicateCandidate>? pool = null)
    {
        var list = photos.Where(p => !p.IsVideo).DistinctBy(p => p.Id).Take(CompareLayout.MaxPhotos).ToList();
        if (list.Count < CompareLayout.MinPhotos) return;
        ClearCells();
        _cts = new CancellationTokenSource();
        _scores = new Dictionary<long, double>();
        _pool.Clear();
        _pool.AddRange((pool ?? list).Where(p => !p.IsVideo).DistinctBy(p => p.Id));
        foreach (var p in list) AddCell(p);
        SyncToggle.IsChecked = true;
        ToastBorder.Visibility = Visibility.Collapsed;
        Visibility = Visibility.Visible;
        TitleText.Text = L("对比 · 滚轮缩放，双击查看 1:1");
        BuildStrip();
        UpdateLayout();
        LayoutCells();
        SetActive(_cells[0]);
        Focus(FocusState.Programmatic);
        // 从多选栏的按钮 / 快捷键打开时，这一轮事件结束后焦点会回到原来的地方：再要一次（和大图一样）
        DispatcherQueue.TryEnqueue(Microsoft.UI.Dispatching.DispatcherQueuePriority.Low, () => { if (IsOpen) Focus(FocusState.Programmatic); });
        var ct = _cts.Token;
        foreach (var c in _cells) _ = LoadAsync(c, ct);
        _ = LoadSharpnessAsync(_pool, ct);
    }

    /// <summary>
    /// 撤销删除以后回到删之前的样子：删掉的放回原来的格子、替补进来的拿掉；
    /// 只剩一张时对比视图已经关了，就重新打开。
    /// </summary>
    private void RestoreLayout(IReadOnlyList<DuplicateCandidate> before, IReadOnlyList<DuplicateCandidate> poolBefore)
    {
        if (!IsOpen || _cts is null)
        {
            Open(before, poolBefore);
            return;
        }
        _pool.Clear();
        _pool.AddRange(poolBefore);
        foreach (var c in _cells.Where(c => before.All(b => b.Id != c.Photo.Id)).ToList())
        {
            c.Full.Source = null;
            c.Thumb.Source = null;
            CellsHost.Children.Remove(c.Frame);
            _cells.Remove(c);
        }
        var added = new List<Cell>();
        for (int i = 0; i < before.Count; i++)
        {
            if (i < _cells.Count && _cells[i].Photo.Id == before[i].Id) continue;
            var existing = _cells.FirstOrDefault(c => c.Photo.Id == before[i].Id);
            if (existing is not null)
            {
                _cells.Remove(existing);
                _cells.Insert(Math.Min(i, _cells.Count), existing);
            }
            else added.Add(AddCell(before[i], i));
        }
        if (_active is null || !_cells.Contains(_active)) SetActive(_cells[0]);
        BuildStrip();
        LayoutCells();
        UpdateSharpest();
        foreach (var c in added) _ = LoadAsync(c, _cts.Token);
        Focus(FocusState.Programmatic);
    }

    public void Close()
    {
        if (!IsOpen) return;
        ClearCells();
        Visibility = Visibility.Collapsed;
        Closed?.Invoke(this, EventArgs.Empty);
    }

    private void ClearCells()
    {
        _cts?.Cancel();
        _cts?.Dispose();
        _cts = null;
        foreach (var c in _cells)
        {
            c.Full.Source = null;
            c.Thumb.Source = null;
        }
        _cells.Clear();
        CellsHost.Children.Clear();
        Strip.Children.Clear();
        _active = null;
    }

    // ---------------- 格子 ----------------

    private sealed class Cell
    {
        public required DuplicateCandidate Photo;
        public required Border Frame;
        public required ScrollViewer Scroller;
        public required Grid Host;
        public required Image Thumb, Full;
        public required TextBlock Info, Badge, Error;
        public required ProgressRing Ring;
        public required StackPanel Actions;
        public required FontIcon FavoriteIcon;
        public required Button FavoriteButton;
        public bool IsFavorite;

        /// <summary>原图转正后的像素尺寸：先用数据库里的，解码以后以解码器为准。</summary>
        public uint OrigW, OrigH;
        public uint DisplayedWidth;
        public bool FullAttempted, Failed;
        public EditRecipe? Recipe;
        public double ViewW, ViewH;

        // 鼠标拖动平移
        public bool PanPressed, Panning;
        public Point PanStart;
        public double PanOffX, PanOffY;

        public bool CanSync => !Failed && OrigW > 0 && OrigH > 0 && ViewW > 0 && ViewH > 0;
        public double Fit => CompareSync.FitScale(OrigW, OrigH, ViewW, ViewH);
    }

    private Cell AddCell(DuplicateCandidate p, int at = -1)
    {
        var thumb = new Image { Stretch = Stretch.Uniform };
        var full = new Image { Stretch = Stretch.Uniform };
        var host = new Grid { HorizontalAlignment = HorizontalAlignment.Center, VerticalAlignment = VerticalAlignment.Center, Background = new SolidColorBrush(Microsoft.UI.Colors.Transparent) };
        host.Children.Add(thumb);
        host.Children.Add(full);
        var scroller = new ScrollViewer
        {
            ZoomMode = ZoomMode.Enabled, MinZoomFactor = 1, MaxZoomFactor = 8,
            HorizontalScrollMode = ScrollMode.Enabled, VerticalScrollMode = ScrollMode.Enabled,
            HorizontalScrollBarVisibility = ScrollBarVisibility.Hidden, VerticalScrollBarVisibility = ScrollBarVisibility.Hidden,
            IsTabStop = false, Content = host,
        };
        var ring = new ProgressRing { IsActive = false, Width = 32, Height = 32, IsHitTestVisible = false };
        var error = new TextBlock
        {
            Visibility = Visibility.Collapsed, HorizontalAlignment = HorizontalAlignment.Center, VerticalAlignment = VerticalAlignment.Center,
            TextAlignment = TextAlignment.Center, TextWrapping = TextWrapping.Wrap, Margin = new Thickness(16), Foreground = new SolidColorBrush(Windows.UI.Color.FromArgb(255, 0xCC, 0xCC, 0xCC)),
        };
        var info = new TextBlock { VerticalAlignment = VerticalAlignment.Center, TextTrimming = TextTrimming.CharacterEllipsis, Opacity = 0.85, Style = (Style)Application.Current.Resources["CaptionTextBlockStyle"] };
        var badge = new TextBlock
        {
            Text = L("最清晰"), VerticalAlignment = VerticalAlignment.Center, Visibility = Visibility.Collapsed, Margin = new Thickness(8, 0, 0, 0),
            Foreground = (Brush)Application.Current.Resources["AccentTextFillColorPrimaryBrush"], Style = (Style)Application.Current.Resources["CaptionTextBlockStyle"],
        };
        var actions = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 2, VerticalAlignment = VerticalAlignment.Center };
        var infoRow = new Grid { Height = InfoHeight, Padding = new Thickness(10, 0, 4, 0) };
        infoRow.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
        infoRow.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        var infoLine = new StackPanel { Orientation = Orientation.Horizontal, VerticalAlignment = VerticalAlignment.Center };
        infoLine.Children.Add(info);
        infoLine.Children.Add(badge);
        infoRow.Children.Add(infoLine);
        Grid.SetColumn(actions, 1);
        infoRow.Children.Add(actions);

        var body = new Grid();
        body.RowDefinitions.Add(new RowDefinition { Height = new GridLength(1, GridUnitType.Star) });
        body.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });
        body.Children.Add(scroller);
        body.Children.Add(ring);
        body.Children.Add(error);
        Grid.SetRow(infoRow, 1);
        body.Children.Add(infoRow);

        var frame = new Border
        {
            BorderThickness = new Thickness(FrameThickness), CornerRadius = new CornerRadius(4),
            Background = new SolidColorBrush(Windows.UI.Color.FromArgb(255, 0x16, 0x16, 0x16)), Child = body,
        };

        var favIcon = new FontIcon { FontSize = 14 };
        var favButton = ActionButton(favIcon, null, L("收藏 (F)"));
        var deleteButton = ActionButton(new FontIcon { Glyph = "\uE74D", FontSize = 14 }, null, L("删除：移到「最近删除」(Delete)"));
        var keepButton = ActionButton(new FontIcon { Glyph = "\uE73E", FontSize = 14 }, L("仅保留此张"), L("其余照片移至「最近删除」"));
        actions.Children.Add(favButton);
        actions.Children.Add(deleteButton);
        actions.Children.Add(keepButton);

        var cell = new Cell
        {
            Photo = p, Frame = frame, Scroller = scroller, Host = host, Thumb = thumb, Full = full,
            Info = info, Badge = badge, Error = error, Ring = ring, Actions = actions, FavoriteIcon = favIcon, FavoriteButton = favButton,
            IsFavorite = p.IsFavorite,
            OrigW = (uint)Math.Max(0, p.Width ?? 0), OrigH = (uint)Math.Max(0, p.Height ?? 0),
        };
        UpdateFavoriteIcon(cell);
        favButton.Click += (_, _) => { SetActive(cell); _ = ToggleFavoriteAsync(cell); };
        deleteButton.Click += (_, _) => _ = TrashAsync([cell]);
        keepButton.Click += (_, _) => _ = TrashAsync(_cells.Where(c => c != cell).ToList());
        info.Text = InfoText(p, cell.OrigW, cell.OrigH);
        ToolTipService.SetToolTip(infoLine, p.FullPath);

        frame.PointerEntered += (_, _) => SetActive(cell);
        scroller.ViewChanging += (_, e) => OnViewChanging(cell, e);
        scroller.ViewChanged += (_, e) => { if (!e.IsIntermediate) CheckFullResolution(); };
        scroller.AddHandler(PointerWheelChangedEvent, new PointerEventHandler((_, e) => OnWheel(cell, e)), handledEventsToo: true);
        host.DoubleTapped += (_, e) => OnDoubleTapped(cell, e);
        host.PointerPressed += (_, e) => OnPanPressed(cell, e);
        host.PointerMoved += (_, e) => OnPanMoved(cell, e);
        host.PointerReleased += (_, e) => EndPan(cell, e);
        host.PointerCaptureLost += (_, e) => EndPan(cell, e);
        host.PointerCanceled += (_, e) => EndPan(cell, e);

        if (at < 0 || at > _cells.Count) at = _cells.Count;
        _cells.Insert(at, cell);
        CellsHost.Children.Add(frame);
        return cell;
    }

    private static Button ActionButton(FontIcon icon, string? text, string tip)
    {
        object content = icon;
        if (text is not null)
        {
            var sp = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 6 };
            sp.Children.Add(icon);
            sp.Children.Add(new TextBlock { Text = text, FontSize = 12, VerticalAlignment = VerticalAlignment.Center });
            content = sp;
        }
        var b = new Button
        {
            Content = content, Background = new SolidColorBrush(Microsoft.UI.Colors.Transparent), BorderThickness = new Thickness(0),
            Padding = new Thickness(8, 5, 8, 5), IsTabStop = false,
        };
        ToolTipService.SetToolTip(b, tip);
        return b;
    }

    private static void UpdateFavoriteIcon(Cell c)
    {
        c.FavoriteIcon.Glyph = c.IsFavorite ? "\uEB52" : "\uEB51";
        c.FavoriteIcon.Foreground = c.IsFavorite
            ? new SolidColorBrush(Windows.UI.Color.FromArgb(255, 0xFF, 0x4D, 0x5E))
            : new SolidColorBrush(Microsoft.UI.Colors.White);
        ToolTipService.SetToolTip(c.FavoriteButton,c.IsFavorite ? L("取消收藏 (F)") : L("收藏 (F)"));
    }

    private static string InfoText(DuplicateCandidate p, uint w, uint h)
    {
        var parts = new List<string> { p.TakenAt.ToString("yyyy-MM-dd HH:mm:ss") };
        if (w > 0 && h > 0) parts.Add($"{w}×{h}");
        parts.Add(ViewModels.DuplicateGroupItem.FormatSize(p.FileSize));
        return string.Join(" · ", parts);
    }

    private void SetActive(Cell? cell)
    {
        _active = cell;
        var accent = (Brush)Application.Current.Resources["AccentFillColorDefaultBrush"];
        var none = new SolidColorBrush(Microsoft.UI.Colors.Transparent);
        foreach (var c in _cells) c.Frame.BorderBrush = c == cell ? accent : none;
    }

    private void CellsHost_SizeChanged(object sender, SizeChangedEventArgs e) => LayoutCells();

    /// <summary>按格子数摆好，每格回到适应格子。</summary>
    private void LayoutCells()
    {
        var rects = CompareLayout.Cells(_cells.Count, CellsHost.ActualWidth, CellsHost.ActualHeight, Gap);
        for (int i = 0; i < _cells.Count && i < rects.Count; i++)
        {
            var c = _cells[i];
            var r = rects[i];
            Canvas.SetLeft(c.Frame, r.X);
            Canvas.SetTop(c.Frame, r.Y);
            c.Frame.Width = r.Width;
            c.Frame.Height = r.Height;
            c.ViewW = Math.Max(1, r.Width - FrameThickness * 2);
            c.ViewH = Math.Max(1, r.Height - FrameThickness * 2 - InfoHeight);
            c.Scroller.Width = c.ViewW;
            c.Scroller.Height = c.ViewH;
            // 格子太窄时信息行只留按钮（式样书第 6 节）
            c.Info.Visibility = r.Width >= NarrowCell ? Visibility.Visible : Visibility.Collapsed;
            LayoutHost(c);
        }
        // 尺寸变了以后先排版再回到适应格子：排版前 ChangeView 会被丢掉，留在原来的放大倍数、挪到左上角
        CellsHost.UpdateLayout();
        foreach (var c in _cells) c.Scroller.ChangeView(0, 0, 1, disableAnimation: true);
    }

    /// <summary>宿主设成「适应格子」的大小；放大上限：原图像素的 2 倍（至少 4 倍），和大图一样。</summary>
    private void LayoutHost(Cell c)
    {
        if (c.OrigW == 0 || c.OrigH == 0)
        {
            c.Host.Width = c.ViewW;
            c.Host.Height = c.ViewH;
            return;
        }
        double f = c.Fit;
        c.Host.Width = Math.Max(1, c.OrigW * f);
        c.Host.Height = Math.Max(1, c.OrigH * f);
        double rs = XamlRoot?.RasterizationScale ?? 1.0;
        c.Scroller.MaxZoomFactor = (float)Math.Max(4, CompareSync.OneToOneZoom(c.OrigW, c.OrigH, c.ViewW, c.ViewH, rs) * 2);
    }

    // ---------------- 解码 ----------------

    private async Task LoadAsync(Cell c, CancellationToken ct)
    {
        var path = c.Photo.FullPath;
        _ = ShowThumbnailAsync(c, ct);
        c.Ring.IsActive = true;
        try
        {
            long id = c.Photo.Id;
            c.Recipe = await Task.Run(() => GetRecipe(id), ct);
            if (ct.IsCancellationRequested) return;
            double rs = XamlRoot?.RasterizationScale ?? 1.0;
            double boxW = Math.Max(1, c.Host.Width * rs), boxH = Math.Max(1, c.Host.Height * rs);
            var recipe = c.Recipe;
            var (bmp, ow, oh) = await PhotoDecode.ToFitAsync(path, recipe, () => LiveVideoFor(id, recipe), boxW, boxH, PhotoDecode.ScreenMaxPixels, ct);
            using (bmp)
            {
                if (ct.IsCancellationRequested) return;
                if (ow != c.OrigW || oh != c.OrigH)
                {
                    // 数据库里没有尺寸或者不准：以解码器为准重新摆
                    c.OrigW = ow;
                    c.OrigH = oh;
                    c.Info.Text = InfoText(c.Photo, ow, oh);
                    LayoutHost(c);
                    if (_active is { } a && a != c && IsSynced) SyncFrom(a);
                }
                var source = new SoftwareBitmapSource();
                await source.SetBitmapAsync(bmp);
                if (ct.IsCancellationRequested) return;
                c.Full.Source = source;
                c.Thumb.Source = null;
                c.DisplayedWidth = (uint)bmp.PixelWidth;
            }
            CheckFullResolution();
        }
        catch (OperationCanceledException) { }
        catch (Exception)
        {
            if (ct.IsCancellationRequested) return;
            // 读不出来的那格不参加同步，其他照常（式样书第 6 节）
            c.Failed = true;
            c.Error.Text = File.Exists(path) ? L("无法读取") : L("文件已不存在");
            c.Error.Visibility = Visibility.Visible;
            c.Thumb.Source = null;
            c.Actions.Visibility = File.Exists(path) ? Visibility.Visible : Visibility.Collapsed;
        }
        finally
        {
            if (!ct.IsCancellationRequested) c.Ring.IsActive = false;
        }
    }

    private async Task ShowThumbnailAsync(Cell c, CancellationToken ct)
    {
        var bmp = await LoadThumbnailAsync(c.Photo, ct);
        if (bmp is not null && !ct.IsCancellationRequested && c.Full.Source is null && !c.Failed) c.Thumb.Source = bmp;
    }

    private async Task<BitmapImage?> LoadThumbnailAsync(DuplicateCandidate p, CancellationToken ct)
    {
        if (_thumbnails is null) return null;
        try
        {
            var path = await _thumbnails.RequestAsync(p.ThumbnailKey, ct);
            if (path is null || ct.IsCancellationRequested) return null;
            var bytes = await File.ReadAllBytesAsync(path, ct);
            using var stream = new InMemoryRandomAccessStream();
            await stream.WriteAsync(bytes.AsBuffer());
            stream.Seek(0);
            var bmp = new BitmapImage();
            await bmp.SetSourceAsync(stream);
            return bmp;
        }
        catch (Exception) { return null; }
    }

    /// <summary>放大到超过屏幕分辨率的格子：解原图尺寸换上去（每格只试一次）。</summary>
    private void CheckFullResolution()
    {
        if (_cts is null) return;
        double rs = XamlRoot?.RasterizationScale ?? 1.0;
        foreach (var c in _cells)
        {
            if (c.FullAttempted || c.Failed) continue;
            if (!PhotoDecode.NeedsFullResolution(c.Host.Width, c.Scroller.ZoomFactor, rs, c.DisplayedWidth, c.OrigW)) continue;
            _ = LoadFullResolutionAsync(c, _cts.Token);
        }
    }

    private async Task LoadFullResolutionAsync(Cell c, CancellationToken ct)
    {
        c.FullAttempted = true;
        c.Ring.IsActive = true;
        try
        {
            long id = c.Photo.Id;
            var recipe = c.Recipe;
            var (bmp, _, _) = await PhotoDecode.ToFitAsync(c.Photo.FullPath, recipe, () => LiveVideoFor(id, recipe), c.OrigW, c.OrigH, PhotoDecode.FullMaxPixels, ct);
            using (bmp)
            {
                if (ct.IsCancellationRequested) return;
                var source = new SoftwareBitmapSource();
                await source.SetBitmapAsync(bmp);
                if (ct.IsCancellationRequested) return;
                c.Full.Source = source;
                c.DisplayedWidth = (uint)bmp.PixelWidth;
            }
        }
        catch (Exception) { }
        finally
        {
            if (!ct.IsCancellationRequested) c.Ring.IsActive = false;
        }
    }

    private EditRecipe? GetRecipe(long photoId)
    {
        if (_recipeGetter is null) return null;
        try { return _recipeGetter(photoId); }
        catch (NotSupportedException) { return null; }
        catch (FormatException) { return null; }
    }

    private string? LiveVideoFor(long photoId, EditRecipe? recipe)
    {
        if (recipe?.UsesLiveVideo != true || _liveResolver is null) return null;
        try { return _liveResolver(photoId); }
        catch (Exception) { return null; }
    }

    // ---------------- 最清晰 ----------------

    private async Task LoadSharpnessAsync(IReadOnlyList<DuplicateCandidate> photos, CancellationToken ct)
    {
        if (_sharpness is null) return;
        try
        {
            _scores = await _sharpness(photos, ct);
            if (!ct.IsCancellationRequested) UpdateSharpest();
        }
        catch (Exception) { }
    }

    /// <summary>「最清晰」标在哪一格（分数差 10% 以上才标）。删掉几格以后要重新算。</summary>
    private void UpdateSharpest()
    {
        var best = CompareLayout.Sharpest(_cells.Select(c => _scores.TryGetValue(c.Photo.Id, out var s) ? s : (double?)null).ToList());
        for (int i = 0; i < _cells.Count; i++)
            _cells[i].Badge.Visibility = best == i ? Visibility.Visible : Visibility.Collapsed;
    }

    // ---------------- 同步 ----------------

    private void OnViewChanging(Cell c, ScrollViewerViewChangingEventArgs e)
    {
        // 只从「当前」那格往外同步：别的格是被带着动的，它们的 ViewChanging 不再往回传
        if (!IsSynced || c != _active || !c.CanSync) return;
        var v = e.NextView;
        var view = CompareSync.Read(c.OrigW, c.OrigH, c.ViewW, c.ViewH, v.ZoomFactor, v.HorizontalOffset, v.VerticalOffset);
        Follow(c, view);
    }

    /// <summary>别的格跟到 <paramref name="source"/> 现在的位置（打开同步、解码后尺寸变了时）。</summary>
    private void SyncFrom(Cell? source)
    {
        if (source is null || !IsSynced || !source.CanSync) return;
        var s = source.Scroller;
        Follow(source, CompareSync.Read(source.OrigW, source.OrigH, source.ViewW, source.ViewH, s.ZoomFactor, s.HorizontalOffset, s.VerticalOffset));
    }

    private void Follow(Cell source, CompareViewport view)
    {
        double fit = source.Fit;
        foreach (var o in _cells)
        {
            if (o == source || !o.CanSync) continue;
            var (z, x, y) = CompareSync.Apply(view, fit, o.OrigW, o.OrigH, o.ViewW, o.ViewH, o.Scroller.MaxZoomFactor);
            o.Scroller.ChangeView(x, y, (float)z, disableAnimation: true);
        }
    }

    /// <summary>都回到适应格子（不同步时只有当前这格）。</summary>
    private void FitAll()
    {
        foreach (var c in _cells)
            if (IsSynced || c == _active) c.Scroller.ChangeView(0, 0, 1);
    }

    // ---------------- 鼠标 ----------------

    private void OnDoubleTapped(Cell c, DoubleTappedRoutedEventArgs e)
    {
        e.Handled = true;
        SetActive(c);
        if (c.Failed) return;
        if (c.Scroller.ZoomFactor > 1.05f)
        {
            FitAll();
            return;
        }
        // 放到原图 1:1（至少 2 倍），以双击的点为中心；别的格经 ViewChanging 跟过去
        double rs = XamlRoot?.RasterizationScale ?? 1.0;
        float z = (float)Math.Clamp(Math.Max(2, CompareSync.OneToOneZoom(c.OrigW, c.OrigH, c.ViewW, c.ViewH, rs)), 1, c.Scroller.MaxZoomFactor);
        var p = e.GetPosition(c.Host);
        c.Scroller.ChangeView(p.X * z - c.ViewW / 2, p.Y * z - c.ViewH / 2, z);
    }

    /// <summary>滚轮直接缩放（以鼠标所在的点为中心）；Ctrl+滚轮、触控板捏合交给 ScrollViewer 自己。</summary>
    private void OnWheel(Cell c, PointerRoutedEventArgs e)
    {
        if ((e.KeyModifiers & VirtualKeyModifiers.Control) != 0 || c.Failed) return;
        e.Handled = true;
        SetActive(c);
        var pt = e.GetCurrentPoint(c.Scroller);
        int delta = pt.Properties.MouseWheelDelta;
        if (delta == 0) return;
        float z0 = c.Scroller.ZoomFactor;
        float z = (float)Math.Clamp(z0 * Math.Pow(1.2, delta / 120.0), 1, c.Scroller.MaxZoomFactor);
        if (Math.Abs(z - z0) < 1e-4) return;
        var p = e.GetCurrentPoint(c.Host).Position;   // 宿主自己的坐标（没放大的）
        c.Scroller.ChangeView(p.X * z - pt.Position.X, p.Y * z - pt.Position.Y, z, disableAnimation: true);
    }

    private void OnPanPressed(Cell c, PointerRoutedEventArgs e)
    {
        var pt = e.GetCurrentPoint(c.Frame);
        if (pt.PointerDeviceType != PointerDeviceType.Mouse || !pt.Properties.IsLeftButtonPressed) return;
        SetActive(c);
        c.PanPressed = true;
        c.Panning = false;
        c.PanStart = pt.Position;
        c.PanOffX = c.Scroller.HorizontalOffset;
        c.PanOffY = c.Scroller.VerticalOffset;
    }

    private void OnPanMoved(Cell c, PointerRoutedEventArgs e)
    {
        if (!c.PanPressed) return;
        var p = e.GetCurrentPoint(c.Frame).Position;
        double dx = p.X - c.PanStart.X, dy = p.Y - c.PanStart.Y;
        if (!c.Panning)
        {
            if (Math.Abs(dx) < PanSlop && Math.Abs(dy) < PanSlop) return;
            c.Panning = true;
            c.Host.CapturePointer(e.Pointer);
        }
        c.Scroller.ChangeView(c.PanOffX - dx, c.PanOffY - dy, null, disableAnimation: true);
        e.Handled = true;
    }

    private void EndPan(Cell c, PointerRoutedEventArgs e)
    {
        if (!c.PanPressed) return;
        c.PanPressed = false;
        if (c.Panning) c.Host.ReleasePointerCapture(e.Pointer);
        c.Panning = false;
    }

    // ---------------- 工具条和按键 ----------------

    private void Fit_Click(object sender, RoutedEventArgs e) => FitAll();

    private void Close_Click(object sender, RoutedEventArgs e) => Close();

    private void OnPreviewKeyDown(object sender, KeyRoutedEventArgs e)
    {
        if (HandleKey(e.Key)) e.Handled = true;
    }

    /// <summary>
    /// 对比视图的快捷键。主窗口在根上先调这个：格子里的 ScrollViewer 放大时会把焦点带走，
    /// 只靠这个控件自己的 PreviewKeyDown 收不到按键。处理了返回 true。
    /// </summary>
    public bool HandleKey(VirtualKey key)
    {
        if (!IsOpen) return false;
        switch (key)
        {
            case VirtualKey.Escape:
                Close();
                break;
            case VirtualKey.S:
                SyncToggle.IsChecked = !IsSynced;
                break;
            case VirtualKey.Number0 or VirtualKey.NumberPad0:
                FitAll();
                break;
            case VirtualKey.F:
                if (_active is { } fa) _ = ToggleFavoriteAsync(fa);
                break;
            case VirtualKey.Delete:
                if (_active is { } da) _ = TrashAsync([da]);
                break;
            case >= VirtualKey.Number1 and <= VirtualKey.Number4:
                Select(key - VirtualKey.Number1);
                break;
            case >= VirtualKey.NumberPad1 and <= VirtualKey.NumberPad4:
                Select(key - VirtualKey.NumberPad1);
                break;
            default:
                return false;
        }
        return true;
    }

    private void Select(int i)
    {
        if (i >= 0 && i < _cells.Count) SetActive(_cells[i]);
    }

    // ---------------- 收藏、删除、只留这张 ----------------

    private async Task ToggleFavoriteAsync(Cell c)
    {
        if (FavoriteSetter is null || !File.Exists(c.Photo.FullPath)) return;
        c.IsFavorite = !c.IsFavorite;
        UpdateFavoriteIcon(c);
        try { await FavoriteSetter(c.Photo.Id, c.IsFavorite); }
        catch (Exception ex)
        {
            App.LogCrash("对比视图收藏", ex);
            c.IsFavorite = !c.IsFavorite;
            UpdateFavoriteIcon(c);
        }
    }

    /// <summary>这几格移到「最近删除」：先从格子里拿掉、剩下的重新排；只剩一张时关掉对比视图（式样书第 2 节第 4 条）。</summary>
    private async Task TrashAsync(IReadOnlyList<Cell> cells)
    {
        if (cells.Count == 0 || TrashPhotos is null || !IsOpen) return;
        var photos = cells.Select(c => c.Photo).ToList();
        // 撤销时回到删之前的样子：哪几格、什么顺序、组里有哪些
        var before = _cells.Select(c => c.Photo).ToList();
        var poolBefore = _pool.ToList();
        foreach (var c in cells)
        {
            c.Full.Source = null;
            c.Thumb.Source = null;
            CellsHost.Children.Remove(c.Frame);
            _cells.Remove(c);
        }
        _pool.RemoveAll(p => photos.Any(x => x.Id == p.Id));
        // 重复项的组里还有没摆出来的：补上空出来的格子
        var refill = _pool.Where(p => _cells.All(c => c.Photo.Id != p.Id)).Take(CompareLayout.MaxPhotos - _cells.Count).ToList();
        if (_cells.Count + refill.Count <= 1) Close();
        else
        {
            var added = refill.Select(p => AddCell(p)).ToList();
            if (_active is null || !_cells.Contains(_active)) SetActive(_cells[0]);
            BuildStrip();
            LayoutCells();
            UpdateSharpest();
            if (_cts is { } cts) foreach (var c in added) _ = LoadAsync(c, cts.Token);
            Focus(FocusState.Programmatic);
        }
        try { await TrashPhotos(photos, () => RestoreLayout(before, poolBefore)); }
        catch (Exception ex) { App.LogCrash("对比视图删除", ex); }
    }

    // ---------------- 组里换一张 ----------------

    /// <summary>组里的照片比格子多时，底下一排缩略图：摆出来的那几张框亮，点别的换进当前那格。</summary>
    private void BuildStrip()
    {
        Strip.Children.Clear();
        bool show = _pool.Count > _cells.Count;
        StripScroller.Visibility = show ? Visibility.Visible : Visibility.Collapsed;
        if (!show || _cts is null) return;
        var ct = _cts.Token;
        var accent = (Brush)Application.Current.Resources["AccentFillColorDefaultBrush"];
        foreach (var p in _pool)
        {
            bool shown = _cells.Any(c => c.Photo.Id == p.Id);
            var img = new Image { Stretch = Stretch.UniformToFill };
            var b = new Border
            {
                Width = 56, Height = 56, CornerRadius = new CornerRadius(4), BorderThickness = new Thickness(2),
                BorderBrush = shown ? accent : new SolidColorBrush(Microsoft.UI.Colors.Transparent),
                Background = new SolidColorBrush(Windows.UI.Color.FromArgb(255, 0x22, 0x22, 0x22)), Child = img,
                Opacity = shown ? 1 : 0.7,
            };
            ToolTipService.SetToolTip(b, shown ? L("正在对比") : L("换入当前格"));
            if (!shown) b.Tapped += (_, _) => SwapIn(p);
            Strip.Children.Add(b);
            _ = SetStripThumbAsync(img, p, ct);
        }
    }

    private async Task SetStripThumbAsync(Image img, DuplicateCandidate p, CancellationToken ct)
    {
        var bmp = await LoadThumbnailAsync(p, ct);
        if (bmp is not null && !ct.IsCancellationRequested) img.Source = bmp;
    }

    private void SwapIn(DuplicateCandidate p)
    {
        if (_cts is null || _cells.Any(c => c.Photo.Id == p.Id)) return;
        var target = _active ?? _cells[^1];
        int at = _cells.IndexOf(target);
        target.Full.Source = null;
        target.Thumb.Source = null;
        CellsHost.Children.Remove(target.Frame);
        _cells.Remove(target);
        var cell = AddCell(p, at);
        BuildStrip();
        LayoutCells();
        SetActive(cell);
        UpdateSharpest();
        _ = LoadAsync(cell, _cts.Token);
    }

    // ---------------- 提示 ----------------

    private Func<Task>? _toastAction;
    private Microsoft.UI.Dispatching.DispatcherQueueTimer? _toastTimer;

    /// <summary>带一个按钮的提示（「已将 1 张移到『最近删除』· 撤销」），10 秒后消失。</summary>
    public void ShowActionToast(string text, string? actionText = null, Func<Task>? action = null)
    {
        ToastText.Text = text;
        ToastAction.Content = actionText;
        ToastAction.Visibility = action is null ? Visibility.Collapsed : Visibility.Visible;
        _toastAction = action;
        ToastBorder.Visibility = Visibility.Visible;
        if (_toastTimer is null)
        {
            _toastTimer = DispatcherQueue.CreateTimer();
            _toastTimer.IsRepeating = false;
            _toastTimer.Tick += (_, _) => ToastBorder.Visibility = Visibility.Collapsed;
        }
        _toastTimer.Stop();
        _toastTimer.Interval = TimeSpan.FromSeconds(action is null ? 4 : 10);
        _toastTimer.Start();
    }

    private async void ToastAction_Click(object sender, RoutedEventArgs e)
    {
        var action = _toastAction;
        _toastAction = null;
        ToastBorder.Visibility = Visibility.Collapsed;
        Focus(FocusState.Programmatic);
        if (action is null) return;
        try { await action(); }
        catch (Exception ex) { App.LogCrash("对比视图提示的按钮", ex); }
    }
}
