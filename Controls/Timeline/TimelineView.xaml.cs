using System;
using System.Collections.Generic;
using System.Linq;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Input;
using Microsoft.UI.Xaml.Media;
using SmartPhoto.Core.Thumbnails;
using SmartPhoto.Core.Timeline;
using Windows.System;

namespace SmartPhoto.Controls.Timeline;

/// <summary>时间线的四种视图（底部悬浮切换条）。</summary>
public enum TimelineViewMode { Year, Month, Day, All }

/// <summary>
/// 时间线：ScrollViewer + ItemsRepeater + 自定义虚拟化布局。
/// 年 / 月 / 日 / 所有照片 四种视图（底部切换条，或 Ctrl+滚轮）。重建行（换视图、改列数、数据刷新）时
/// 都会以一张照片为锚点，保证它在屏幕上的位置不变。
/// </summary>
public sealed partial class TimelineView : UserControl
{
    /// <summary>缩略图间隙。</summary>
    private const double Spacing = 3;
    private const long MemoryCacheBytes = 96L * 1024 * 1024;

    /// <summary>Ctrl+滚轮的缩放顺序：格子从小到大。</summary>
    private static readonly TimelineViewMode[] s_zoomOrder =
        [TimelineViewMode.Year, TimelineViewMode.All, TimelineViewMode.Month, TimelineViewMode.Day];

    private readonly TimelineVirtualizingLayout _layout = new();
    private TimelineContext? _ctx;
    private TimelineIndex _index = TimelineIndex.Empty;
    private TimelineViewMode _mode = TimelineViewMode.Day;
    private TimelineModel? _model;
    private bool _syncingModeBar;
    private TimelineStats _stats = TimelineStats.Empty;
    private (string Title, string Subtitle) _lastHeader;
    private (int Key, TimelineIndex? Index, string Text) _monthPlaces;
    private List<YearCard> _years = [];

    // 年卡片：最小 320 × 240，间距 20（和 XAML 里的 UniformGridLayout 一致）
    private const double YearCardMinWidth = 320, YearCardHeight = 240, YearCardSpacing = 20;

    /// <summary>锚点：哪张照片（按 id，数据刷新后下标会变）+ 它所在行顶部距离视口顶部多少。</summary>
    private readonly record struct Anchor(long PhotoId, double OffsetInViewport);

    public TimelineView()
    {
        InitializeComponent();
        Repeater.Layout = _layout;
        Scroller.SizeChanged += (_, _) => OnWidthChanged();
        Scroller.ViewChanged += (_, _) => UpdateHeader();
        // Ctrl+滚轮切换视图。handledEventsToo：ScrollViewer 自己会先处理滚轮事件
        Scroller.AddHandler(PointerWheelChangedEvent, new PointerEventHandler(OnPointerWheelChanged), handledEventsToo: true);
        YearScroller.AddHandler(PointerWheelChangedEvent, new PointerEventHandler(OnPointerWheelChanged), handledEventsToo: true);
    }

    /// <summary>当前视图。</summary>
    public TimelineViewMode Mode => _mode;

    /// <summary>
    /// 标题区该显示什么：(大标题, 副标题, 总数摘要)。月/日视图的大标题是当前滚动到的月份。
    /// 总数摘要（「1,234 张照片、56 个视频」）给相簿页用。
    /// </summary>
    public event EventHandler<(string Title, string Subtitle, string Summary)>? HeaderChanged;

    /// <param name="liveResolver">照片 id → 实况视频路径（后台线程调用），网格里悬停播放实况用。</param>
    /// <param name="recipes">照片 id → 编辑配方（后台线程调用）：悬停时放选了的效果（循环、来回）。</param>
    public void Initialize(ThumbnailService thumbnails, Func<long, string?>? liveResolver = null,
        Func<long, Core.Editing.EditRecipe?>? recipes = null)
    {
        _ctx = new TimelineContext(thumbnails, new ThumbnailMemoryCache(MemoryCacheBytes))
        {
            PhotoInvoked = (index, i, cell) => PhotoInvoked?.Invoke(this, (index, i, cell)),
            SelectionChanged = () => SelectionChanged?.Invoke(this, EventArgs.Empty),
            LiveHover = liveResolver is null ? null : new LiveHoverPlayer(liveResolver, DispatcherQueue, recipes),
            DragOut = (ids, args) => DragOut?.Invoke(ids, args) ?? false,
        };
        Repeater.ItemTemplate = new TimelineElementFactory(_ctx);
        YearRepeater.ItemTemplate = new YearCardFactory(_ctx, OpenYear);
    }

    /// <summary>从格子拖出照片：主窗口填数据（docs/design/drag-out.md）；返回 false 时不能拖（比如最近删除）。</summary>
    public Func<IReadOnlyList<long>, DragStartingEventArgs, bool>? DragOut { get; set; }

    /// <summary>列表为空时中间显示的话（图库、相簿、最近删除各不相同）。</summary>
    public string EmptyMessage
    {
        get => EmptyText.Text;
        set => EmptyText.Text = value;
    }

    // ---------------- 多选 ----------------

    /// <summary>多选模式（标题栏「选择」）。退出时清空选择。</summary>
    public bool IsSelecting
    {
        get => _ctx?.IsSelecting ?? false;
        set
        {
            if (_ctx is null || _ctx.IsSelecting == value) return;
            _ctx.IsSelecting = value;
            if (!value) _ctx.Selected.Clear();
            RefreshSelectionVisuals();
            SelectionChanged?.Invoke(this, EventArgs.Empty);
        }
    }

    /// <summary>
    /// 格子右上角标「精选」的照片（回忆的「看全部照片」，docs/design/memories.md 第 2 节）；null = 不标。
    /// 在 <c>SetIndex</c> 之前设，格子重新绑定时就会画上。
    /// </summary>
    public IReadOnlySet<long>? HighlightedPhotos
    {
        get => _ctx?.Highlighted;
        set { if (_ctx is not null) _ctx.Highlighted = value; }
    }

    /// <summary>选中的照片 id（只含当前列表里还在的）。</summary>
    public IReadOnlyCollection<long> SelectedIds
    {
        get
        {
            if (_ctx is null) return [];
            return _ctx.Selected.Where(id => _index.IndexOf(id) >= 0).ToList();
        }
    }

    /// <summary>选中的照片变了（包括进入 / 退出多选）。</summary>
    public event EventHandler? SelectionChanged;

    /// <summary>全选当前列表（Ctrl+A）。</summary>
    public void SelectAll()
    {
        if (_ctx is not { IsSelecting: true }) return;
        foreach (var p in _index.Photos) _ctx.Selected.Add(p.Id);
        RefreshSelectionVisuals();
        SelectionChanged?.Invoke(this, EventArgs.Empty);
    }

    public void ClearSelection()
    {
        if (_ctx is null || _ctx.Selected.Count == 0) return;
        _ctx.Selected.Clear();
        RefreshSelectionVisuals();
        SelectionChanged?.Invoke(this, EventArgs.Empty);
    }

    private void RefreshSelectionVisuals()
    {
        int n = VisualTreeHelper.GetChildrenCount(Repeater);
        for (int i = 0; i < n; i++)
            if (VisualTreeHelper.GetChild(Repeater, i) is PhotoRowView row) row.RefreshSelection();
    }

    /// <summary>点击了某张照片：(照片快照, 下标, 格子元素)。</summary>
    public event EventHandler<(TimelineIndex Index, int PhotoIndex, FrameworkElement Cell)>? PhotoInvoked;

    /// <summary>
    /// 这张照片的格子当前在屏幕上的位置（相对 relativeTo）。格子没实例化或不在可见区域时返回 null。
    /// 调用前应先 <see cref="ScrollPhotoIntoView"/>。
    /// </summary>
    public Windows.Foundation.Rect? TryGetCellBounds(long photoId, UIElement relativeTo)
    {
        Scroller.UpdateLayout();
        int n = VisualTreeHelper.GetChildrenCount(Repeater);
        for (int i = 0; i < n; i++)
        {
            if (VisualTreeHelper.GetChild(Repeater, i) is not PhotoRowView row) continue;
            if (row.TryGetCell(photoId) is not { } cell || cell.ActualWidth <= 0) continue;

            // 回收的元素会被 ItemsRepeater 摆到很远的地方：只认在视口里的
            var inView = cell.TransformToVisual(Scroller).TransformBounds(new Windows.Foundation.Rect(0, 0, cell.ActualWidth, cell.ActualHeight));
            if (inView.Bottom <= 0 || inView.Top >= Scroller.ViewportHeight) continue;

            return cell.TransformToVisual(relativeTo).TransformBounds(new Windows.Foundation.Rect(0, 0, cell.ActualWidth, cell.ActualHeight));
        }
        return null;
    }

    /// <summary>如果这张照片不在可见范围内，滚动到让它出现在视口上部三分之一处（关闭大图后用）。</summary>
    public void ScrollPhotoIntoView(long photoId)
    {
        if (_model is null) return;
        int idx = _model.Index.IndexOf(photoId);
        if (idx < 0) return;
        var row = _model.Rows[_model.FindRowForPhoto(idx)];
        double top = Scroller.VerticalOffset, bottom = top + Scroller.ViewportHeight;
        if (row.Top >= top && row.Top + row.Height <= bottom) return;
        Scroller.ChangeView(null, Math.Max(0, row.Top - Scroller.ViewportHeight / 3), null, disableAnimation: true);
    }

    /// <summary>
    /// 换成新的照片快照（扫描有新结果、换相簿时）。默认保持当前看到的照片不动；
    /// resetScroll 时回到最上面（换了相簿）。
    /// </summary>
    public void SetIndex(TimelineIndex index, bool resetScroll = false)
    {
        var anchor = resetScroll ? null : CaptureAnchor(0, 0);
        _index = index;
        _stats = TimelineStats.Compute(index);
        _lastHeader = default;
        Rebuild(anchor);
    }

    /// <summary>缩略图缓存被清空后调用：丢掉内存缓存，所有格子重新请求。</summary>
    public void ResetThumbnails()
    {
        if (_ctx is null) return;
        // 年视图：Rebuild 会换数据源，卡片按新的代数重新加载封面
        _ctx.Memory.Clear();
        _ctx.Generation++;
        Rebuild(CaptureAnchor(0, 0));
    }

    // ---------------- 尺寸 ----------------

    private double ContentWidth => Math.Max(0, Scroller.ActualWidth - Repeater.Margin.Left - Repeater.Margin.Right);

    private static TimelineGrouping GroupingOf(TimelineViewMode m) => m switch
    {
        TimelineViewMode.Year => TimelineGrouping.Year,
        TimelineViewMode.All => TimelineGrouping.All,
        _ => TimelineGrouping.Day,
    };

    /// <summary>缩略图最小宽度：列数 = 可用宽度 / 最小宽度（向下取整），格子再拉伸铺满。</summary>
    private static double MinCellSize(TimelineViewMode m) => m switch
    {
        TimelineViewMode.Year => 56,
        TimelineViewMode.Month => 120,
        TimelineViewMode.All => 84,
        _ => 180,
    };

    /// <summary>分组标题行高（含上一组的留白）。所有照片视图没有分组标题。</summary>
    private static double HeaderHeight(TimelineViewMode m) => m switch
    {
        TimelineViewMode.Year => 64,
        TimelineViewMode.All => 0,
        _ => 48,
    };

    private static (int Columns, double CellSize) ComputeMetrics(double width, TimelineViewMode m)
    {
        double min = MinCellSize(m);
        int cols = Math.Max(1, (int)((width + Spacing) / (min + Spacing)));
        double cell = Math.Max(1, (width - Spacing * (cols - 1)) / cols);
        return (cols, Math.Floor(cell * 10) / 10);
    }

    private void OnWidthChanged()
    {
        if (_mode == TimelineViewMode.Year) return;   // 年卡片由 UniformGridLayout 自己排
        if (_model is null)
        {
            if (_index.Count > 0) Rebuild(null);
            return;
        }

        var (cols, cell) = ComputeMetrics(ContentWidth, _mode);
        var anchor = CaptureAnchor(0, 0);
        if (cols != _model.Columns)
        {
            Rebuild(anchor);
        }
        else if (Math.Abs(cell - _model.CellSize) > 0.05)
        {
            // 列数不变：原地更新行高，行对象和已显示的图都保留
            // 行的测量约束（宽、高）变了，ItemsRepeater 重新测量时它们会自动重排
            _model.UpdateMetrics(cell, Spacing, HeaderHeight(_mode));
            _layout.Invalidate();
            RestoreAnchor(anchor);
        }
    }

    // ---------------- 重建与锚点 ----------------

    private void Rebuild(Anchor? anchor)
    {
        if (_ctx is null) return;
        _ctx.LiveHover?.Stop();
        if (_mode == TimelineViewMode.Year)
        {
            RebuildYears(anchor);
            return;
        }
        if (Scroller.Visibility != Visibility.Visible)
        {
            // 从年视图回来：先让网格的 ScrollViewer 拿到宽度
            YearScroller.Visibility = Visibility.Collapsed;
            YearRepeater.ItemsSource = null;
            _years = [];
            Scroller.Visibility = Visibility.Visible;
            RootGrid.UpdateLayout();
        }

        double width = ContentWidth;
        if (_index.Count == 0 || width <= 0)
        {
            _model = null;
            _ctx.Model = null;
            _layout.Model = null;
            Repeater.ItemsSource = null;
            EmptyText.Visibility = _index.Count == 0 ? Visibility.Visible : Visibility.Collapsed;
            UpdateHeader();
            return;
        }

        EmptyText.Visibility = Visibility.Collapsed;
        // 有分组标题时，第一个标题行上方的留白就是和页面标题的间距；所有照片视图没有标题行，补上同样的间距
        Repeater.Margin = new Thickness(28, _mode == TimelineViewMode.All ? 16 : 0, 28, 96);
        var (cols, cell) = ComputeMetrics(width, _mode);
        var model = TimelineModel.Build(_index, GroupingOf(_mode), cols);
        model.UpdateMetrics(cell, Spacing, HeaderHeight(_mode));

        // 三处必须同时换：工厂、布局、数据源
        _model = model;
        _ctx.Model = model;
        _layout.Model = model;
        Repeater.ItemsSource = model.Rows;

        RestoreAnchor(anchor);
        UpdateHeader();
    }

    /// <summary>
    /// 年视图：每年一张卡片。网格的行全部丢掉（省内存），回到网格时按锚点重建。
    /// 锚点所在的那一年滚到最上面。
    /// </summary>
    private void RebuildYears(Anchor? anchor)
    {
        _model = null;
        _ctx!.Model = null;
        _layout.Model = null;
        Repeater.ItemsSource = null;
        Scroller.Visibility = Visibility.Collapsed;
        YearScroller.Visibility = Visibility.Visible;
        EmptyText.Visibility = _index.Count == 0 ? Visibility.Visible : Visibility.Collapsed;

        _years = YearCard.Build(_index);
        YearRepeater.ItemsSource = null;   // 换数据源，卡片重新绑定（缩略图代数可能变了）
        YearRepeater.ItemsSource = _years;
        RootGrid.UpdateLayout();

        double target = 0;
        if (anchor is { } a && _index.IndexOf(a.PhotoId) is >= 0 and var idx)
        {
            int year = _index.DateAt(idx).Year;
            int card = _years.FindIndex(y => y.Year == year);
            if (card >= 0) target = (card / YearColumns) * (YearCardHeight + YearCardSpacing);
        }
        YearScroller.ChangeView(null, target, null, disableAnimation: true);
        UpdateHeader();
    }

    private int YearColumns
    {
        get
        {
            double w = Math.Max(0, YearScroller.ActualWidth - YearRepeater.Margin.Left - YearRepeater.Margin.Right);
            return Math.Max(1, (int)((w + YearCardSpacing) / (YearCardMinWidth + YearCardSpacing)));
        }
    }

    /// <summary>年视图里，视口最上面那一行第一张卡片所在年份的第一张照片。</summary>
    private Anchor? CaptureYearAnchor()
    {
        if (_years.Count == 0) return null;
        int row = (int)(YearScroller.VerticalOffset / (YearCardHeight + YearCardSpacing) + 0.3);
        var card = _years[Math.Clamp(row * YearColumns, 0, _years.Count - 1)];
        return new Anchor(_index.Photos[card.FirstIndex].Id, 0);
    }

    /// <summary>点了某一年的卡片：进入「月」视图，这一年最新的那天出现在最上面。</summary>
    private void OpenYear(YearCard card)
    {
        if (card.FirstIndex >= _index.Count) return;
        var anchor = new Anchor(_index.Photos[card.FirstIndex].Id, 0);
        _mode = TimelineViewMode.Month;
        Rebuild(anchor);
        PlayGroupingTransition(zoomingIn: true, ActualWidth / 2, ActualHeight / 3);
        SyncModeBar();
    }

    /// <summary>记下视口中 (x, y) 处的照片，以及它所在行在视口中的位置。</summary>
    private Anchor? CaptureAnchor(double viewportX, double viewportY)
    {
        if (_mode == TimelineViewMode.Year) return CaptureYearAnchor();
        if (_model is null || _model.Rows.Count == 0) return null;
        // 还在最顶上时不锚定，新照片出现在顶部时直接显示出来
        if (Scroller.VerticalOffset < 1 && viewportY == 0) return null;

        double contentY = Scroller.VerticalOffset + viewportY;
        int idx = _model.PhotoIndexAt(viewportX, contentY);
        if (idx < 0) return null;
        var row = _model.Rows[_model.FindRowForPhoto(idx)];
        return new Anchor(_model.Index.Photos[idx].Id, row.Top - Scroller.VerticalOffset);
    }

    private void RestoreAnchor(Anchor? anchor)
    {
        if (_model is null) return;
        double target = 0;
        if (anchor is { } a)
        {
            int idx = _model.Index.IndexOf(a.PhotoId);
            if (idx >= 0)
            {
                int r = _model.FindRowForPhoto(idx);
                // 锚点要求贴顶、而这一行正好是一组的第一行：把这一组的日期标题也露出来
                double offset = a.OffsetInViewport == 0 && r > 0 && _model.Rows[r - 1].Kind == TimelineRowKind.Header
                    ? _model.Rows[r - 1].Height : a.OffsetInViewport;
                target = Math.Max(0, _model.Rows[r].Top - offset);
            }
        }
        // 先让 ScrollViewer 拿到新的内容高度，否则 ChangeView 会被旧高度截断
        Scroller.UpdateLayout();
        Scroller.ChangeView(null, target, null, disableAnimation: true);
    }

    // ---------------- 视图切换 ----------------

    private void Mode_Checked(object sender, RoutedEventArgs e)
    {
        // InitializeComponent 期间（默认选中「日」）也会触发，那时还没初始化
        if (_syncingModeBar || _ctx is null) return;
        var b = sender as RadioButton;
        var m = b == YearItem ? TimelineViewMode.Year
              : b == MonthItem ? TimelineViewMode.Month
              : b == AllItem ? TimelineViewMode.All
              : TimelineViewMode.Day;
        // 按钮切换：以视口正中的照片为锚点
        SetMode(m, ContentWidth / 2, Scroller.ViewportHeight / 2);
    }

    private void OnPointerWheelChanged(object sender, PointerRoutedEventArgs e)
    {
        // KeyModifiers 在某些输入来源（远程桌面、模拟输入）下不带 Ctrl，再查一次实时键盘状态
        bool ctrl = (e.KeyModifiers & VirtualKeyModifiers.Control) != 0
            || Microsoft.UI.Input.InputKeyboardSource.GetKeyStateForCurrentThread(VirtualKey.Control)
                .HasFlag(Windows.UI.Core.CoreVirtualKeyStates.Down);
        if (!ctrl) return;
        e.Handled = true;

        int delta = e.GetCurrentPoint(Scroller).Properties.MouseWheelDelta;
        int i = Array.IndexOf(s_zoomOrder, _mode);
        var m = s_zoomOrder[Math.Clamp(i + (delta > 0 ? 1 : -1), 0, s_zoomOrder.Length - 1)];
        if (m == _mode) return;

        // 滚轮切换：以鼠标下面那张照片为锚点
        var p = e.GetCurrentPoint(Scroller).Position;
        SetMode(m, p.X - Repeater.Margin.Left, p.Y);
    }

    private void SetMode(TimelineViewMode m, double viewportX, double viewportY)
    {
        if (m == _mode) return;
        var anchor = CaptureAnchor(viewportX, viewportY);
        if (_mode == TimelineViewMode.Year || m == TimelineViewMode.Year)
        {
            // 进出年视图：按年份对齐，不按鼠标位置（年卡片和网格没有对应的位置）
            (viewportX, viewportY) = (ContentWidth / 2, ActualHeight / 3);
        }
        else if (anchor is { } a)
        {
            // 锚点照片的行要回到同一个纵向位置（鼠标所在高度附近）
            anchor = a with { OffsetInViewport = Math.Max(0, viewportY - MinCellSize(m) / 2) };
        }
        bool zoomingIn = Array.IndexOf(s_zoomOrder, m) > Array.IndexOf(s_zoomOrder, _mode);   // 格子变大
        _mode = m;
        Rebuild(anchor);
        PlayGroupingTransition(zoomingIn, viewportX + Repeater.Margin.Left, viewportY);
        SyncModeBar();
    }

    private void SyncModeBar()
    {
        _syncingModeBar = true;
        var item = _mode switch
        {
            TimelineViewMode.Year => YearItem,
            TimelineViewMode.Month => MonthItem,
            TimelineViewMode.All => AllItem,
            _ => DayItem,
        };
        item.IsChecked = true;
        _syncingModeBar = false;
    }

    /// <summary>
    /// 切换视图：新布局以缩放点为中心，从略小（放大时）或略大（缩小时）弹到原尺寸并淡入，
    /// 像 iOS 照片在年/月/日之间缩放的感觉。缩放的是视口本身，不碰内容坐标。
    /// </summary>
    private void PlayGroupingTransition(bool zoomingIn, double viewportX, double viewportY)
    {
        if (!Motion.Enabled) return;
        var v = Motion.VisualOf(_mode == TimelineViewMode.Year ? YearScroller : Scroller);
        var c = v.Compositor;
        v.CenterPoint = new System.Numerics.Vector3((float)viewportX, (float)viewportY, 0);
        float from = zoomingIn ? 0.88f : 1.12f;
        v.StartAnimation("Scale", Motion.Vector(c, new System.Numerics.Vector3(from, from, 1), System.Numerics.Vector3.One, Motion.Normal, Motion.EaseOut(c)));
        v.StartAnimation("Opacity", Motion.Scalar(c, 0.2f, 1f, Motion.Fast));
    }

    // ---------------- 标题区 ----------------

    private void UpdateHeader()
    {
        var st = _stats;
        string summary = GroupHeaderView.FormatCount(st.Photos, st.Videos);
        string title, subtitle;
        if (_index.Count == 0)
        {
            (title, subtitle, summary) = (L("图库"), "", "");
        }
        else if (_mode == TimelineViewMode.Year)
        {
            title = L("年");
            subtitle = st.FirstYear == st.LastYear ? $"{st.FirstYear} · {summary}" : $"{st.FirstYear} – {st.LastYear} · {summary}";
        }
        else if (_mode == TimelineViewMode.All)
        {
            (title, subtitle) = (L("所有照片"), summary);
        }
        else
        {
            // 月 / 日：大标题是视口顶部那一行所在的月份
            DateTime d = _index.DateAt(0);
            if (_model is { Rows.Count: > 0 } model)
                d = model.Rows[model.FindRowAt(Scroller.VerticalOffset + 1)].GroupDate;
            title = LocDate.Format(d, DateStyle.YearMonth);
            int key = d.Year * 100 + d.Month;
            var m = st.Months.TryGetValue(key, out var ms) ? ms : default;
            subtitle = L($"{m.Days} 天 · {GroupHeaderView.FormatCount(m.Photos, m.Videos)}");
            // 滚动时每帧都会进来：同一个月的地名只算一次
            if (_monthPlaces.Key != key || _monthPlaces.Index != _index)
                _monthPlaces = (key, _index, string.Join(L("、"), _index.TopPlaces(m.Start, m.Photos + m.Videos, 2)));
            if (_monthPlaces.Text.Length > 0) subtitle += $" · {_monthPlaces.Text}";
        }

        if (_lastHeader == (title, subtitle)) return;
        _lastHeader = (title, subtitle);
        HeaderChanged?.Invoke(this, (title, subtitle, summary));
    }
}

/// <summary>标题区用的统计：总数、年份范围、每个月的天数和张数。换照片快照时算一次。</summary>
internal sealed class TimelineStats
{
    public static TimelineStats Empty { get; } = new();

    public int Photos { get; private init; }
    public int Videos { get; private init; }
    public int FirstYear { get; private init; }
    public int LastYear { get; private init; }
    /// <summary>年*100+月 → 这个月的天数、张数，以及在照片数组里的起点（同一个月的照片是连续的）。</summary>
    public Dictionary<int, (int Days, int Photos, int Videos, int Start)> Months { get; } = new();

    public static TimelineStats Compute(TimelineIndex index)
    {
        if (index.Count == 0) return Empty;
        var s = new TimelineStats
        {
            Photos = index.Count - index.VideoCount,
            Videos = index.VideoCount,
            // 升序时第一张最旧
            FirstYear = Math.Min(index.DateAt(0).Year, index.DateAt(index.Count - 1).Year),
            LastYear = Math.Max(index.DateAt(0).Year, index.DateAt(index.Count - 1).Year),
        };
        int lastDay = -1;
        for (int i = 0; i < index.Count; i++)
        {
            var p = index.Photos[i];
            var d = index.DateAt(i);
            int month = d.Year * 100 + d.Month, day = month * 100 + d.Day;
            if (!s.Months.TryGetValue(month, out var m)) m.Start = i;
            if (day != lastDay) m.Days++;   // 照片按这个日期排好，同一天的连在一起
            if (p.IsVideo) m.Videos++; else m.Photos++;
            s.Months[month] = m;
            lastDay = day;
        }
        return s;
    }
}
