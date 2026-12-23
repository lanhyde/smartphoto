using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using Microsoft.UI.Text;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Media;
using SmartPhoto.Core;
using SmartPhoto.Core.Timeline;
using Windows.Foundation;

namespace SmartPhoto.Controls.Timeline;

/// <summary>ItemsRepeater 的元素工厂：标题行和照片行各有一个复用池。</summary>
internal sealed partial class TimelineElementFactory(TimelineContext ctx) : IElementFactory
{
    private readonly Stack<GroupHeaderView> _headers = new();
    private readonly List<PhotoRowView> _photoRows = new();

    public UIElement GetElement(ElementFactoryGetArgs args)
    {
        var row = (TimelineRow)args.Data;
        var model = ctx.Model!;
        if (row.Kind == TimelineRowKind.Header)
        {
            var h = _headers.Count > 0 ? _headers.Pop() : new GroupHeaderView();
            h.Bind(model, row);
            return h;
        }

        var r = TakePhotoRow(model.Index.Photos[row.StartIndex].Id);
        r.Bind(ctx, model, row);
        return r;
    }

    /// <summary>
    /// 优先拿回之前显示同一批照片的行：数据刷新（扫描中每几秒一次）会让整个 ItemsRepeater 重置，
    /// 这样大部分行能原样保留图像，不会闪。
    /// </summary>
    private PhotoRowView TakePhotoRow(long firstPhotoId)
    {
        if (_photoRows.Count == 0) return new PhotoRowView();
        int pick = _photoRows.Count - 1;
        for (int i = 0; i < _photoRows.Count; i++)
        {
            if (_photoRows[i].FirstPhotoId == firstPhotoId) { pick = i; break; }
        }
        var r = _photoRows[pick];
        _photoRows[pick] = _photoRows[^1];
        _photoRows.RemoveAt(_photoRows.Count - 1);
        return r;
    }

    public void RecycleElement(ElementFactoryRecycleArgs args)
    {
        switch (args.Element)
        {
            case PhotoRowView r:
                r.Release();
                _photoRows.Add(r);
                break;
            case GroupHeaderView h:
                _headers.Push(h);
                break;
        }
    }
}

/// <summary>
/// 分组标题：日期 16px 粗体 +「地点 · N 张」12px 灰色（地点取这一天照片最多的两个地名）。
/// 行高里上面空出来的部分就是组与组之间的留白。
/// </summary>
internal sealed partial class GroupHeaderView : Grid
{
    private readonly TextBlock _title = new() { FontWeight = FontWeights.Bold, VerticalAlignment = VerticalAlignment.Bottom };
    private readonly TextBlock _subtitle = new() { FontSize = 12, VerticalAlignment = VerticalAlignment.Bottom, Margin = new Thickness(10, 0, 0, 2) };

    public GroupHeaderView()
    {
        Padding = new Thickness(0, 0, 0, 10);
        var panel = new StackPanel { Orientation = Orientation.Horizontal, VerticalAlignment = VerticalAlignment.Bottom };
        panel.Children.Add(_title);
        panel.Children.Add(_subtitle);
        Children.Add(panel);
        _title.Foreground = (Brush)Application.Current.Resources["AppTextPrimaryBrush"];
        _subtitle.Foreground = (Brush)Application.Current.Resources["AppTextSecondaryBrush"];
    }

    public void Bind(TimelineModel model, TimelineRow row)
    {
        _title.FontSize = model.Grouping switch
        {
            TimelineGrouping.Year => 26,
            TimelineGrouping.Month => 20,
            _ => 16,
        };
        _title.Text = FormatTitle(model.Grouping, row.GroupDate);
        _subtitle.Text = WithPlaces(model.Index.TopPlaces(row.StartIndex, row.Count, 2),
                                    FormatCount(row.Count - row.VideoCount, row.VideoCount), L("、"));
    }

    /// <summary>「松户市、东京 · 12 张」；没有地名时只有张数。</summary>
    public static string WithPlaces(IReadOnlyList<string> places, string counts, string separator) =>
        places.Count == 0 ? counts : $"{string.Join(separator, places)} · {counts}";

    /// <summary>「12 张」「10 张照片、2 个视频」「3 个视频」。</summary>
    public static string FormatCount(int photos, int videos) => (photos, videos) switch
    {
        (_, 0) => L($"{photos:N0} 张"),
        (0, _) => L($"{videos:N0} 个视频"),
        _ => L($"{photos:N0} 张照片、{videos:N0} 个视频"),
    };

    public static string FormatTitle(TimelineGrouping grouping, DateTime d) => grouping switch
    {
        TimelineGrouping.Year => L($"{d.Year}年"),
        TimelineGrouping.Month => LocDate.Format(d, DateStyle.YearMonth),
        _ => LocDate.Format(d, d.Year == DateTime.Today.Year ? DateStyle.MonthDayWeekday : DateStyle.DateWeekday),
    };
}

/// <summary>一排照片格子。格子对象在行内复用，行本身由工厂复用。</summary>
internal sealed partial class PhotoRowView : Panel
{
    private readonly List<PhotoCell> _cells = new();
    private TimelineModel? _model;
    private TimelineRow? _row;

    public void Bind(TimelineContext ctx, TimelineModel model, TimelineRow row)
    {
        _model = model;
        _row = row;
        while (_cells.Count < row.Count)
        {
            var cell = new PhotoCell();
            _cells.Add(cell);
            Children.Add(cell.Root);
        }

        for (int i = 0; i < _cells.Count; i++)
        {
            var cell = _cells[i];
            if (i < row.Count)
            {
                cell.Root.Visibility = Visibility.Visible;
                cell.Bind(ctx, model, row.StartIndex + i);
            }
            else
            {
                cell.Unbind();
                cell.Root.Visibility = Visibility.Collapsed;
            }
        }
        InvalidateMeasure();
    }

    /// <summary>这一行当前正显示这张照片的话，返回它的格子（关闭大图时飞回去用）。回收了的行不算。</summary>
    public FrameworkElement? TryGetCell(long photoId)
    {
        if (_row is null) return null;
        for (int i = 0; i < _row.Count && i < _cells.Count; i++)
            if (_cells[i].PhotoId == photoId) return _cells[i].Root;
        return null;
    }

    /// <summary>进入 / 退出多选、全选、清空之后：刷新这一行格子的勾选状态。</summary>
    public void RefreshSelection()
    {
        if (_row is null) return;
        for (int i = 0; i < _row.Count && i < _cells.Count; i++) _cells[i].UpdateSelection();
    }

    /// <summary>这一行（最近一次）显示的第一张照片的 id，回收后仍保留。</summary>
    public long FirstPhotoId => _cells.Count > 0 ? _cells[0].PhotoId : -1;

    /// <summary>被回收：停止还没完成的加载，但保留已显示的图像，以便马上又被用于同一批照片时不闪。</summary>
    public void Release()
    {
        foreach (var c in _cells) c.CancelLoad();
        _row = null;
    }

    protected override Size MeasureOverride(Size availableSize)
    {
        double cell = _model?.CellSize ?? 0;
        var size = new Size(cell, cell);
        foreach (var c in _cells)
            if (c.Root.Visibility == Visibility.Visible) c.Root.Measure(size);
        double width = double.IsInfinity(availableSize.Width) ? 0 : availableSize.Width;
        return new Size(width, cell + (_model?.Spacing ?? 0));
    }

    protected override Size ArrangeOverride(Size finalSize)
    {
        if (_model is null || _row is null) return finalSize;
        double cell = _model.CellSize, step = cell + _model.Spacing;
        for (int i = 0; i < _cells.Count; i++)
        {
            if (i < _row.Count) _cells[i].Root.Arrange(new Rect(i * step, 0, cell, cell));
        }
        return finalSize;
    }
}

internal sealed class PhotoCell
{
    private static Brush? s_placeholder;
    private static Brush? s_white;
    private static Brush? s_topFade;
    private static Brush? s_bottomFade;

    private readonly Image _image = new() { Stretch = Stretch.UniformToFill, HorizontalAlignment = HorizontalAlignment.Center, VerticalAlignment = VerticalAlignment.Center };
    private readonly Grid _content = new();
    /// <summary>悬停时盖一层 8% 白色，看起来亮 8%。</summary>
    private readonly Border _hover = new() { Opacity = 0, IsHitTestVisible = false };
    /// <summary>四角的角标层。第一次遇到需要角标的照片时才创建。</summary>
    private Grid? _badges;
    private CancellationTokenSource? _cts;
    private long _photoId = -1;
    // 缩略图的键（id + 路径 + 大小 + 修改时间 + 配方）：编辑过、或者 id 被别的文件重用了
    // （SQLite 会重用删掉的最大 id：移进私密相册再移出、最近删除清空后再扫描），都要重新加载
    private ThumbnailKey? _key;
    private int _generation;
    private double _decodedFor;

    public Border Root { get; }
    public long PhotoId => _photoId;

    // 点击时要打开的是哪一张：每次 Bind 都更新（即使图像保留不重载，下标也可能因数据刷新而变）
    private TimelineContext? _ctx;
    private TimelineIndex? _index;
    private int _photoIndex = -1;

    public PhotoCell()
    {
        s_placeholder ??= (Brush)Application.Current.Resources["ControlAltFillColorSecondaryBrush"];
        s_white ??= new SolidColorBrush(Microsoft.UI.Colors.White);
        _hover.Background = s_white;
        _content.Children.Add(_image);
        _content.Children.Add(_hover);
        // 圆角 4px，Border 会把图片裁成圆角
        Root = new Border { Background = s_placeholder, Child = _content, CornerRadius = new CornerRadius(4) };
        Root.Tapped += (_, e) =>
        {
            if (_ctx is { IsSelecting: true } ctx && _photoId >= 0)
            {
                e.Handled = true;
                if (!ctx.Selected.Remove(_photoId)) ctx.Selected.Add(_photoId);
                UpdateSelection();
                ctx.SelectionChanged?.Invoke();
                return;
            }
            if (_ctx?.PhotoInvoked is { } invoke && _index is not null && _photoIndex >= 0)
            {
                e.Handled = true;
                invoke(_index, _photoIndex, Root);
            }
        };
        Root.PointerEntered += (_, _) =>
        {
            _hover.Opacity = 0.08;
            if (_isLive && _photoId >= 0) _ctx?.LiveHover?.Hover(_photoId, _content);
        };
        Root.PointerExited += (_, _) => EndHover();
        Root.PointerCanceled += (_, _) => EndHover();
        // 拖到别的程序（docs/design/drag-out.md）：多选时拖一个选中的格子 = 拖全部选中的
        Root.CanDrag = true;
        Root.DragStarting += (_, args) =>
        {
            EndHover();
            if (_ctx is not { } ctx || _photoId < 0) { args.Cancel = true; return; }
            IReadOnlyList<long> ids = ctx.IsSelecting && ctx.Selected.Contains(_photoId) && ctx.Model is { } m
                ? m.Index.Photos.Where(p => ctx.Selected.Contains(p.Id)).Select(p => p.Id).ToList()   // 按时间线顺序
                : [_photoId];
            if (ctx.DragOut?.Invoke(ids, args) != true) args.Cancel = true;
        };
    }

    /// <summary>当前照片是实况照片（悬停时播放）。</summary>
    private bool _isLive;

    private void EndHover()
    {
        _hover.Opacity = 0;
        if (_photoId >= 0) _ctx?.LiveHover?.Leave(_photoId);
    }

    public void Bind(TimelineContext ctx, TimelineModel model, int photoIndex)
    {
        _ctx = ctx;
        _index = model.Index;
        _photoIndex = photoIndex;
        var photo = model.Index.Photos[photoIndex];
        if (photo.Id != _photoId && _photoId >= 0) ctx.LiveHover?.Leave(_photoId);   // 格子换了照片
        _isLive = photo.IsLive && !photo.IsVideo;
        UpdateBadges(photo, model.CellSize);
        _cellSize = model.CellSize;
        // 同一张照片、格子大小差不多、图已经有了或正在加载：什么都不用做
        var key = model.Index.GetThumbnailKey(photoIndex);
        if (photo.Id == _photoId && _key == key && _generation == ctx.Generation
            && (_image.Source is not null || _cts is not null)
            && Math.Abs(_decodedFor - model.CellSize) < model.CellSize * 0.25)
            return;

        Unbind();
        _photoId = photo.Id;
        UpdateSelection();
        _key = key;
        _generation = ctx.Generation;
        _decodedFor = model.CellSize;
        var cts = new CancellationTokenSource();
        _cts = cts;
        _ = LoadAsync(ctx, model, photoIndex, cts);
    }

    // ---------------- 多选 ----------------
    // 多选模式下右上角一个圆圈；选中后圆圈变成强调色的对勾，照片缩小一点、加一圈强调色边框（和 iOS / Windows 照片类似）。

    private double _cellSize;
    private Grid? _selectionLayer;
    private Border? _selectionRing;
    private Border? _checkCircle;
    private FontIcon? _checkMark;

    public void UpdateSelection()
    {
        var ctx = _ctx;
        bool selecting = ctx is { IsSelecting: true } && _photoId >= 0 && _cellSize >= 32;
        bool selected = selecting && ctx!.Selected.Contains(_photoId);
        if (!selecting)
        {
            if (_selectionLayer is not null) _selectionLayer.Visibility = Visibility.Collapsed;
            _content.Scale = System.Numerics.Vector3.One;
            return;
        }
        EnsureSelectionLayer();
        var accent = (Brush)Application.Current.Resources["AccentFillColorDefaultBrush"];
        _selectionLayer!.Visibility = Visibility.Visible;
        _selectionRing!.BorderBrush = selected ? accent : null;
        _checkCircle!.Background = selected ? accent : s_dim;
        _checkCircle.BorderBrush = s_white;
        _checkMark!.Visibility = selected ? Visibility.Visible : Visibility.Collapsed;
        // 选中的照片往里缩一点，留出边框的位置
        _content.CenterPoint = new System.Numerics.Vector3((float)(_cellSize / 2), (float)(_cellSize / 2), 0);
        _content.Scale = selected ? new System.Numerics.Vector3(0.9f, 0.9f, 1) : System.Numerics.Vector3.One;
    }

    private static Brush? s_dim;

    private void EnsureSelectionLayer()
    {
        if (_selectionLayer is not null) return;
        s_dim ??= new SolidColorBrush(Windows.UI.Color.FromArgb(0x40, 0, 0, 0));
        _selectionRing = new Border { BorderThickness = new Thickness(3), CornerRadius = new CornerRadius(4) };
        _checkMark = new FontIcon { Glyph = "\uE73E", FontSize = 11, Foreground = s_white };
        _checkCircle = new Border
        {
            Width = 20, Height = 20, CornerRadius = new CornerRadius(10), BorderThickness = new Thickness(1.5),
            Margin = new Thickness(6), HorizontalAlignment = HorizontalAlignment.Right, VerticalAlignment = VerticalAlignment.Top,
            Child = _checkMark,
        };
        _selectionLayer = new Grid { IsHitTestVisible = false };
        _selectionLayer.Children.Add(_selectionRing);
        _selectionLayer.Children.Add(_checkCircle);
        // 在 _content 外面（不跟着照片缩小）：Root 的子元素换成 Grid(_content, 选择层)
        var host = new Grid();
        Root.Child = null;
        host.Children.Add(_content);
        host.Children.Add(_selectionLayer);
        Root.Child = host;
    }

    /// <summary>当前显示的缩略图（打开大图时拿去垫底）。</summary>
    public Microsoft.UI.Xaml.Media.ImageSource? ImageSource => _image.Source;

    // ---------------- 角标 ----------------
    // 白色线性图标：左上 = 实况照片；右上 = 已编辑；左下 = 收藏（实心心形）；右下 = 视频时长。
    // 有角标的一侧加一条淡淡的渐变，浅色照片上也看得清。格子太小（年视图）时不显示。

    private Grid? _liveIcon;
    private FontIcon? _editedIcon;
    private FontIcon? _favoriteIcon;
    private TextBlock? _durationText;
    private Border? _rawLabel;
    private Border? _pickLabel;
    private FontIcon? _cloudIcon;
    private Border? _topFade;
    private Border? _bottomFade;

    private void UpdateBadges(TimelinePhoto photo, double cellSize)
    {
        bool video = photo.IsVideo;
        bool live = photo.IsLive && !video, edited = photo.IsEdited && !video, fav = photo.IsFavorite;
        bool cloud = photo.IsOnlineOnly;
        bool raw = photo.HasRaw && !video && cellSize >= 72;   // RAW 或 RAW+JPEG（docs/design/raw.md）；小格子不显示文字
        bool pick = _ctx?.Highlighted?.Contains(photo.Id) == true && cellSize >= 72;   // 回忆里精选的
        if ((!video && !live && !edited && !fav && !cloud && !raw && !pick) || cellSize < 48)
        {
            if (_badges is not null) _badges.Visibility = Visibility.Collapsed;
            return;
        }
        EnsureBadges();
        _liveIcon!.Visibility = live ? Visibility.Visible : Visibility.Collapsed;
        _editedIcon!.Visibility = edited ? Visibility.Visible : Visibility.Collapsed;
        _favoriteIcon!.Visibility = fav ? Visibility.Visible : Visibility.Collapsed;
        _durationText!.Visibility = video ? Visibility.Visible : Visibility.Collapsed;
        _cloudIcon!.Visibility = cloud ? Visibility.Visible : Visibility.Collapsed;
        _rawLabel!.Visibility = raw ? Visibility.Visible : Visibility.Collapsed;
        _pickLabel!.Visibility = pick ? Visibility.Visible : Visibility.Collapsed;
        _editedIcon.Margin = new Thickness(6, 6, pick ? 46 : 6, 6);   // 两个都有时「已编辑」往左让开
        if (video) _durationText.Text = FormatDuration(photo.ShownDurationMs);
        _topFade!.Visibility = live || edited || pick ? Visibility.Visible : Visibility.Collapsed;
        _bottomFade!.Visibility = video || fav || raw ? Visibility.Visible : Visibility.Collapsed;
        _badges!.Visibility = Visibility.Visible;
    }

    private void EnsureBadges()
    {
        if (_badges is not null) return;
        var white = s_white!;
        s_topFade ??= Fade(top: true);
        s_bottomFade ??= Fade(top: false);

        _topFade = new Border { Height = 32, VerticalAlignment = VerticalAlignment.Top, Background = s_topFade };
        _bottomFade = new Border { Height = 32, VerticalAlignment = VerticalAlignment.Bottom, Background = s_bottomFade };

        // 实况图标：虚线外圈 + 实线内圈 + 实心圆点（和查看器里的「实况」一样）
        _liveIcon = new Grid { Width = 16, Height = 16, Margin = new Thickness(6), HorizontalAlignment = HorizontalAlignment.Left, VerticalAlignment = VerticalAlignment.Top };
        _liveIcon.Children.Add(new Microsoft.UI.Xaml.Shapes.Ellipse { Stroke = white, StrokeThickness = 1.2, StrokeDashArray = [1.4, 1.4] });
        _liveIcon.Children.Add(new Microsoft.UI.Xaml.Shapes.Ellipse { Width = 9, Height = 9, Stroke = white, StrokeThickness = 1.2 });
        _liveIcon.Children.Add(new Microsoft.UI.Xaml.Shapes.Ellipse { Width = 3.5, Height = 3.5, Fill = white });

        // 已编辑：调节滑杆
        _editedIcon = new FontIcon { Glyph = "\uE9E9", FontSize = 13, Foreground = white, Margin = new Thickness(6), HorizontalAlignment = HorizontalAlignment.Right, VerticalAlignment = VerticalAlignment.Top };
        // 收藏：实心心形
        _favoriteIcon = new FontIcon { Glyph = "\uEB52", FontSize = 13, Foreground = white, Margin = new Thickness(6), HorizontalAlignment = HorizontalAlignment.Left, VerticalAlignment = VerticalAlignment.Bottom };
        // 视频时长
        _durationText = new TextBlock
        {
            FontSize = 11,
            FontWeight = FontWeights.SemiBold,
            Foreground = white,
            Margin = new Thickness(0, 0, 7, 5),
            HorizontalAlignment = HorizontalAlignment.Right,
            VerticalAlignment = VerticalAlignment.Bottom,
        };

        // RAW：右下角一个小小的描边「RAW」（照片没有时长，右下角空着）
        _rawLabel = new Border
        {
            BorderBrush = white, BorderThickness = new Thickness(1), CornerRadius = new CornerRadius(3),
            Padding = new Thickness(3, 0, 3, 1), Margin = new Thickness(0, 0, 6, 6),
            HorizontalAlignment = HorizontalAlignment.Right, VerticalAlignment = VerticalAlignment.Bottom,
            Child = new TextBlock { Text = "RAW", FontSize = 9, FontWeight = FontWeights.SemiBold, Foreground = white },
        };

        // 回忆里精选的：右上角一个强调色的小标签「精选」
        _pickLabel = new Border
        {
            CornerRadius = new CornerRadius(4), Padding = new Thickness(5, 1, 5, 2), Margin = new Thickness(0, 6, 6, 0),
            HorizontalAlignment = HorizontalAlignment.Right, VerticalAlignment = VerticalAlignment.Top,
            Background = (Brush)Application.Current.Resources["AppAccentBrush"],
            Child = new TextBlock
            {
                Text = L("精选"), FontSize = 10, FontWeight = FontWeights.SemiBold,
                Foreground = (Brush)Application.Current.Resources["AppAccentTextBrush"],
            },
        };

        // 网盘「仅在线」：格子中间一朵云（没有缩略图，打开时才下载）
        _cloudIcon = new FontIcon
        {
            Glyph = "", FontSize = 20, Opacity = 0.6,
            HorizontalAlignment = HorizontalAlignment.Center, VerticalAlignment = VerticalAlignment.Center,
        };

        _badges = new Grid { IsHitTestVisible = false };
        _badges.Children.Add(_topFade);
        _badges.Children.Add(_bottomFade);
        _badges.Children.Add(_liveIcon);
        _badges.Children.Add(_editedIcon);
        _badges.Children.Add(_favoriteIcon);
        _badges.Children.Add(_durationText);
        _badges.Children.Add(_rawLabel);
        _badges.Children.Add(_pickLabel);
        _badges.Children.Add(_cloudIcon);
        // 角标在悬停层下面：悬停变亮不影响白色图标
        _content.Children.Insert(1, _badges);

        static Brush Fade(bool top)
        {
            var b = new LinearGradientBrush { StartPoint = new Point(0, top ? 0 : 1), EndPoint = new Point(0, top ? 1 : 0) };
            b.GradientStops.Add(new GradientStop { Color = Windows.UI.Color.FromArgb(0x70, 0, 0, 0), Offset = 0 });
            b.GradientStops.Add(new GradientStop { Color = Windows.UI.Color.FromArgb(0, 0, 0, 0), Offset = 1 });
            return b;
        }
    }

    /// <summary>「0:07」「12:34」「1:02:03」。不知道时长时只显示一个播放符号。</summary>
    public static string FormatDuration(int ms)
    {
        if (ms <= 0) return "▶";
        var t = TimeSpan.FromMilliseconds(ms + 500);   // 四舍五入到秒
        return t.TotalHours >= 1 ? $"{(int)t.TotalHours}:{t.Minutes:00}:{t.Seconds:00}" : $"{t.Minutes}:{t.Seconds:00}";
    }

    private async System.Threading.Tasks.Task LoadAsync(TimelineContext ctx, TimelineModel model, int photoIndex, CancellationTokenSource cts)
    {
        await ctx.LoadAsync(_image, model.Index, photoIndex, model.CellSize, cts.Token);
        if (_cts == cts)
        {
            _cts = null;
            cts.Dispose();
        }
    }

    /// <summary>停止正在进行的加载，保留已显示的图像。</summary>
    public void CancelLoad()
    {
        if (_photoId >= 0) _ctx?.LiveHover?.Leave(_photoId);   // 行被回收
        // 先把字段清掉再 Cancel：Cancel 可能同步跑完加载任务的后续代码，那段代码也会碰 _cts
        var cts = _cts;
        if (cts is null) return;
        _cts = null;
        cts.Cancel();
        cts.Dispose();
    }

    public void Unbind()
    {
        CancelLoad();
        _image.Source = null;
        _photoId = -1;
    }
}
