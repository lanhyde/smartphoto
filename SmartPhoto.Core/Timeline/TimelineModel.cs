namespace SmartPhoto.Core.Timeline;

/// <summary>分组方式。All = 不分组，连续网格（没有标题行）。数值只追加。</summary>
public enum TimelineGrouping { Year, Month, Day, All }

public enum TimelineRowKind { Header, Photos }

/// <summary>
/// 时间线里的一行：要么是分组标题，要么是一排照片。
/// Top/Height 由 <see cref="TimelineModel.UpdateMetrics"/> 计算；窗口宽度变了但列数没变时原地更新，
/// 这样界面不需要重建行对象，滚动位置和已显示的缩略图都能保留。
/// </summary>
public sealed class TimelineRow
{
    public TimelineRowKind Kind { get; init; }
    /// <summary>照片行：这一行第一张照片的下标；标题行：这一组第一张照片的下标。</summary>
    public int StartIndex { get; init; }
    /// <summary>照片行：这一行的照片数；标题行：这一组的照片总数。</summary>
    public int Count { get; init; }
    /// <summary>标题行：这一组里的视频数。</summary>
    public int VideoCount { get; init; }
    /// <summary>这一组第一张照片的日期（<see cref="TimelineIndex.DateAt"/>：通常是最新一张的拍摄时间），用来显示标题。</summary>
    public DateTime GroupDate { get; init; }
    /// <summary>这一组最后一张的日期（标题里显示时间范围用）。</summary>
    public DateTime GroupEndDate { get; init; }

    public double Top { get; internal set; }
    public double Height { get; internal set; }
}

/// <summary>
/// 把 <see cref="TimelineIndex"/> 按 年/月/日（<see cref="TimelineIndex.DateAt"/> 的日期）分组并按列数切成行，预先算好每一行的纵坐标。
/// 行高全部确定，所以滚动条长度准确、跳转精确，虚拟化布局只要二分查找就能找到可见行。
/// </summary>
public sealed class TimelineModel
{
    private readonly List<TimelineRow> _rows;

    public TimelineIndex Index { get; }
    public TimelineGrouping Grouping { get; }
    public int Columns { get; }
    public List<TimelineRow> Rows => _rows;

    public double CellSize { get; private set; }
    public double Spacing { get; private set; }
    public double HeaderHeight { get; private set; }
    public double TotalHeight { get; private set; }

    private TimelineModel(TimelineIndex index, TimelineGrouping grouping, int columns, List<TimelineRow> rows)
    {
        Index = index;
        Grouping = grouping;
        Columns = columns;
        _rows = rows;
    }

    public static TimelineModel Build(TimelineIndex index, TimelineGrouping grouping, int columns)
    {
        if (columns < 1) throw new ArgumentOutOfRangeException(nameof(columns));
        var photos = index.Photos;
        var rows = new List<TimelineRow>(photos.Count / columns + 64);

        int start = 0;
        while (start < photos.Count)
        {
            var key = GroupKey(index.DateTicksAt(start), grouping);
            int end = start + 1;
            int videos = photos[start].IsVideo ? 1 : 0;
            while (end < photos.Count && GroupKey(index.DateTicksAt(end), grouping) == key)
            {
                if (photos[end].IsVideo) videos++;
                end++;
            }

            if (grouping != TimelineGrouping.All) rows.Add(new TimelineRow
            {
                Kind = TimelineRowKind.Header,
                StartIndex = start,
                Count = end - start,
                VideoCount = videos,
                GroupDate = index.DateAt(start),
                GroupEndDate = index.DateAt(end - 1),
            });
            for (int i = start; i < end; i += columns)
            {
                rows.Add(new TimelineRow
                {
                    Kind = TimelineRowKind.Photos,
                    StartIndex = i,
                    Count = Math.Min(columns, end - i),
                    GroupDate = index.DateAt(start),
                    GroupEndDate = index.DateAt(end - 1),
                });
            }
            start = end;
        }

        return new TimelineModel(index, grouping, columns, rows);
    }

    /// <summary>分组键：年 → yyyy，月 → yyyymm，日 → yyyymmdd。按墙上时间分组，不做时区换算。</summary>
    public static int GroupKey(long takenAtTicks, TimelineGrouping grouping)
    {
        var d = new DateTime(takenAtTicks);
        return grouping switch
        {
            TimelineGrouping.Year => d.Year,
            TimelineGrouping.Month => d.Year * 100 + d.Month,
            TimelineGrouping.All => 0,
            _ => d.Year * 10000 + d.Month * 100 + d.Day,
        };
    }

    /// <summary>计算每行的位置。照片行高 = 格子边长 + 间距。</summary>
    public void UpdateMetrics(double cellSize, double spacing, double headerHeight)
    {
        CellSize = cellSize;
        Spacing = spacing;
        HeaderHeight = headerHeight;

        double y = 0;
        foreach (var row in _rows)
        {
            row.Top = y;
            row.Height = row.Kind == TimelineRowKind.Header ? headerHeight : cellSize + spacing;
            y += row.Height;
        }
        TotalHeight = y;
    }

    /// <summary>返回覆盖纵坐标 y 的行下标（越界时夹到首尾）。没有行时返回 -1。</summary>
    public int FindRowAt(double y)
    {
        if (_rows.Count == 0) return -1;
        int lo = 0, hi = _rows.Count - 1;
        while (lo < hi)
        {
            int mid = (lo + hi + 1) >> 1;
            if (_rows[mid].Top <= y) lo = mid;
            else hi = mid - 1;
        }
        return lo;
    }

    /// <summary>返回包含第 photoIndex 张照片的照片行下标。</summary>
    public int FindRowForPhoto(int photoIndex)
    {
        if (_rows.Count == 0) return -1;
        int lo = 0, hi = _rows.Count - 1;
        // 找最后一个 StartIndex <= photoIndex 的行；标题行和它后面第一行照片行 StartIndex 相同，
        // 所以找到的一定是照片行
        while (lo < hi)
        {
            int mid = (lo + hi + 1) >> 1;
            if (_rows[mid].StartIndex <= photoIndex) lo = mid;
            else hi = mid - 1;
        }
        return lo;
    }

    /// <summary>
    /// 视口里 (x, y) 处对应的照片下标：落在标题上就取这一组的第一张。用于切换缩放级别时保持位置。
    /// </summary>
    public int PhotoIndexAt(double x, double y)
    {
        int r = FindRowAt(y);
        if (r < 0) return -1;
        var row = _rows[r];
        if (row.Kind == TimelineRowKind.Header) return row.StartIndex;
        int col = (int)Math.Clamp(x / (CellSize + Spacing), 0, row.Count - 1);
        return row.StartIndex + col;
    }
}
