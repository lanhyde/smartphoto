using SmartPhoto.Core.Storage;

namespace SmartPhoto.Core.Timeline;

/// <summary>时间线里一张照片或一个视频的轻量信息（全部常驻内存）。</summary>
public readonly record struct TimelinePhoto(
    long Id,
    int FolderIndex,
    string RelativePath,
    long FileSize,
    long MTimeTicks,
    long TakenAtTicks,
    int Width,
    int Height,
    byte Orientation,
    MediaType MediaType = MediaType.Photo,
    int DurationMs = 0,
    string? RecipeHash = null,
    bool IsLive = false,
    bool IsFavorite = false,
    bool IsScreenshot = false,
    int PlaceId = -1,
    long TrashedAtTicks = 0,
    bool IsOnlineOnly = false,   // 网盘「仅在线」：没有缩略图，打开时才下载（docs/design/folder-watch.md）
    bool HasRaw = false,         // 这张是 RAW，或者有藏起来的 RAW 搭档（RAW+JPEG，docs/design/raw.md）
    int TrimStartMs = 0,         // 视频剪掉的开头（毫秒，0 = 没剪，docs/design/video-edit.md）
    int TrimEndMs = 0)           // 视频剪到哪里（毫秒，0 = 没剪）
{
    /// <summary>
    /// 网格角上、大图顶上显示的时长：剪过头尾的视频是剪后的（docs/design/video-edit.md 第 8 节）。
    /// <see cref="DurationMs"/> 还是文件的时长（找实况视频、回忆挑片段用它）。
    /// </summary>
    public int ShownDurationMs => TrimStartMs == 0 && TrimEndMs == 0 || DurationMs <= 0
        ? DurationMs
        : (int)Math.Round(Editing.VideoTrim.DurationMs(Trim, DurationMs));

    /// <summary>剪头尾（没剪是 <see cref="Editing.VideoSettings.None"/>）。</summary>
    public Editing.VideoSettings Trim => TrimStartMs == 0 && TrimEndMs == 0
        ? Editing.VideoSettings.None
        : new Editing.VideoSettings { TrimStartMs = TrimStartMs > 0 ? TrimStartMs : null, TrimEndMs = TrimEndMs > 0 ? TrimEndMs : null };

    /// <summary>在「最近删除」里（<see cref="TrashedAtTicks"/> 是放进去的 UTC 时间）。</summary>
    public bool IsTrashed => TrashedAtTicks != 0;

    /// <summary>编辑过（有配方）。</summary>
    public bool IsEdited => RecipeHash is not null;

    public bool IsVideo => MediaType == MediaType.Video;

    public DateTime TakenAt => new(TakenAtTicks, DateTimeKind.Unspecified);

    /// <summary>按 EXIF 方向转正后的宽高比（宽/高）。尺寸未知时返回 null。</summary>
    public double? DisplayAspect
    {
        get
        {
            if (Width <= 0 || Height <= 0) return null;
            bool swap = Orientation is >= 5 and <= 8;
            return swap ? (double)Height / Width : (double)Width / Height;
        }
    }
}

/// <summary>按哪个日期排序、分组（「最近删除」可以选删除日期）。数值只追加，存在设置里。</summary>
public enum TimelineDateKey { TakenAt, TrashedAt }

/// <summary>
/// 某一时刻的照片快照：照片数组 + id 到下标的映射。不可变，可以跨线程共享。
/// 默认按拍摄时间倒序；<see cref="Sort"/> 可以换成按删除日期、或者升序，分组标题跟着用 <see cref="DateAt"/>。
/// </summary>
public sealed class TimelineIndex
{
    private readonly Dictionary<long, int> _indexById;
    /// <summary>按删除日期时每张的本地墙上时间（ticks），和 Photos 一一对应；按拍摄日期时为 null。</summary>
    private readonly long[]? _dateTicks;
    private readonly TimeZoneInfo? _zone;

    public IReadOnlyList<LibraryFolder> Folders { get; }
    public IReadOnlyList<TimelinePhoto> Photos { get; }
    public int Count => Photos.Count;
    public int VideoCount { get; }

    /// <summary>地名表：<see cref="TimelinePhoto.PlaceId"/> 是这里的下标（没有地名数据时为空）。</summary>
    public IReadOnlyList<string> PlaceNames { get; }

    private PlaceIndex? _places;

    /// <summary>按地名搜索用（只含这条时间线里出现过的地点；第一次用到时建）。</summary>
    public PlaceIndex Places => _places ??= new PlaceIndex(PlaceNames, Photos.Select(p => p.PlaceId).Where(i => i >= 0));

    /// <summary>排序、分组用的日期。</summary>
    public TimelineDateKey DateKey { get; }

    /// <summary>旧的在前（默认新的在前）。</summary>
    public bool Ascending { get; }

    public static TimelineIndex Empty { get; } = new([], []);

    private TimelineIndex(IReadOnlyList<LibraryFolder> folders, List<TimelinePhoto> photos, IReadOnlyList<string>? placeNames = null,
                          TimelineDateKey dateKey = TimelineDateKey.TakenAt, bool ascending = false, TimeZoneInfo? zone = null)
    {
        Folders = folders;
        Photos = photos;
        PlaceNames = placeNames ?? [];
        DateKey = dateKey;
        Ascending = ascending;
        _zone = zone;
        _indexById = new Dictionary<long, int>(photos.Count);
        if (dateKey == TimelineDateKey.TrashedAt) _dateTicks = new long[photos.Count];
        for (int i = 0; i < photos.Count; i++)
        {
            _indexById[photos[i].Id] = i;
            if (photos[i].IsVideo) VideoCount++;
            if (_dateTicks is not null) _dateTicks[i] = TrashedWallTicks(photos[i], zone ?? TimeZoneInfo.Local);
        }
    }

    /// <summary>删除时间（存的是 UTC）换成本地墙上时间，和拍摄时间一样按墙上时间分组；不在最近删除里的退回拍摄时间。</summary>
    private static long TrashedWallTicks(in TimelinePhoto p, TimeZoneInfo zone) =>
        p.TrashedAtTicks == 0 ? p.TakenAtTicks
        : TimeZoneInfo.ConvertTimeFromUtc(new DateTime(p.TrashedAtTicks, DateTimeKind.Utc), zone).Ticks;

    /// <summary>第 i 张排序、分组用的日期（墙上时间 ticks）：拍摄时间或删除时间。</summary>
    public long DateTicksAt(int i) => _dateTicks?[i] ?? Photos[i].TakenAtTicks;

    /// <summary>第 i 张排序、分组用的日期：分组标题、年卡片、标题区的月份都用它。</summary>
    public DateTime DateAt(int i) => new(DateTicksAt(i), DateTimeKind.Unspecified);

    /// <summary>
    /// 换一种顺序：按 <paramref name="key"/> 排，<paramref name="ascending"/> 为 true 时旧的在前。
    /// 同一时刻的按拍摄时间、再按 id，和原来的倒序一样稳定。拍摄日期倒序就是数据库的顺序，直接返回自己。
    /// </summary>
    /// <param name="zone">删除时间换算成墙上时间用的时区（测试用）；默认本机时区。</param>
    public TimelineIndex Sort(TimelineDateKey key, bool ascending, TimeZoneInfo? zone = null)
    {
        if (key == DateKey && ascending == Ascending && zone is null) return this;
        var list = new List<TimelinePhoto>(Photos);
        if (key == TimelineDateKey.TakenAt && !ascending)
        {
            list.Sort(static (a, b) => b.TakenAtTicks != a.TakenAtTicks ? b.TakenAtTicks.CompareTo(a.TakenAtTicks) : b.Id.CompareTo(a.Id));
            return new TimelineIndex(Folders, list, PlaceNames);
        }
        var z = zone ?? TimeZoneInfo.Local;
        int sign = ascending ? 1 : -1;
        long Primary(in TimelinePhoto p) => key == TimelineDateKey.TrashedAt ? TrashedWallTicks(p, z) : p.TakenAtTicks;
        var keyed = list.Select(p => (Key: Primary(p), Photo: p)).ToList();
        keyed.Sort((a, b) =>
        {
            int c = a.Key.CompareTo(b.Key);
            if (c == 0) c = a.Photo.TakenAtTicks.CompareTo(b.Photo.TakenAtTicks);
            if (c == 0) c = a.Photo.Id.CompareTo(b.Photo.Id);
            return c * sign;
        });
        return new TimelineIndex(Folders, keyed.Select(k => k.Photo).ToList(), PlaceNames, key, ascending, zone);
    }

    /// <param name="geocoder">有 GPS 的照片用它查地名（填 <see cref="TimelinePhoto.PlaceId"/>）；null 时不查。</param>
    public static TimelineIndex Load(LibraryDatabase db, Geo.PlaceGeocoder? geocoder = null, bool trash = false)
    {
        var (folders, photos, names) = db.LoadTimeline(geocoder, trash);
        return new TimelineIndex(folders, photos, names);
    }

    /// <summary>测试用。照片必须已按拍摄时间倒序。</summary>
    public static TimelineIndex FromPhotos(IReadOnlyList<LibraryFolder> folders, List<TimelinePhoto> photos, IReadOnlyList<string>? placeNames = null) =>
        new(folders, photos, placeNames);

    /// <summary>这张照片的地名（没有 GPS 或附近没有地点时为 null）。</summary>
    public string? PlaceOf(in TimelinePhoto p) => p.PlaceId >= 0 && p.PlaceId < PlaceNames.Count ? PlaceNames[p.PlaceId] : null;

    /// <summary>
    /// [start, start+count) 这一段照片里出现最多的几个地名，按张数从多到少。
    /// 分组标题（「松户市 · 6 张」）、月份副标题、年卡片摘要用。
    /// </summary>
    public IReadOnlyList<string> TopPlaces(int start, int count, int max)
    {
        if (PlaceNames.Count == 0 || max <= 0) return [];
        // 按名字数：不同的地点可能同名（几个「中央区」），标题里只出现一次
        var counts = new Dictionary<string, (int Count, int First)>(StringComparer.Ordinal);
        int end = Math.Min(Photos.Count, start + count);
        for (int i = Math.Max(0, start); i < end; i++)
        {
            int id = Photos[i].PlaceId;
            if (id < 0 || id >= PlaceNames.Count) continue;
            var name = PlaceNames[id];
            counts[name] = counts.TryGetValue(name, out var c) ? (c.Count + 1, c.First) : (1, id);
        }
        return counts.OrderByDescending(kv => kv.Value.Count).ThenBy(kv => kv.Value.First)
            .Take(max).Select(kv => kv.Key).ToList();
    }

    /// <summary>只留下满足条件的照片（智能相簿、搜索结果），顺序不变。</summary>
    public TimelineIndex Filter(Func<TimelinePhoto, bool> predicate)
    {
        var list = new List<TimelinePhoto>();
        foreach (var p in Photos)
            if (predicate(p)) list.Add(p);
        return new TimelineIndex(Folders, list, PlaceNames, DateKey, Ascending, _zone);
    }

    /// <summary>满足条件的照片数。</summary>
    public int CountWhere(Func<TimelinePhoto, bool> predicate)
    {
        int n = 0;
        foreach (var p in Photos)
            if (predicate(p)) n++;
        return n;
    }

    public int IndexOf(long photoId) => _indexById.TryGetValue(photoId, out var i) ? i : -1;

    public string GetFullPath(int index)
    {
        var p = Photos[index];
        return Path.Combine(Folders[p.FolderIndex].Path, p.RelativePath);
    }

    public ThumbnailKey GetThumbnailKey(int index)
    {
        var p = Photos[index];
        return new ThumbnailKey(p.Id, Path.Combine(Folders[p.FolderIndex].Path, p.RelativePath), p.FileSize, p.MTimeTicks, p.RecipeHash);
    }
}
