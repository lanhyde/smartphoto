namespace SmartPhoto.Core.Editing;

/// <summary>
/// 多张照片一起改拍摄时间（式样书 docs/design/date-location.md 3.3）。只做计算，写数据库由调用方做。
/// 时间都是墙上时间（Kind = Unspecified）。
/// </summary>
public static class DateAdjust
{
    /// <summary>
    /// 整体平移：最早那张设成 <paramref name="newEarliest"/>，其余加上同样的差值，顺序和间隔都不变。
    /// 用来修相机时间设错、出国没改时区。
    /// </summary>
    public static IReadOnlyList<(long Id, DateTime TakenAt)> Shift(IReadOnlyList<(long Id, DateTime TakenAt)> photos, DateTime newEarliest)
    {
        if (photos.Count == 0) return [];
        var delta = newEarliest - photos.Min(p => p.TakenAt);
        return photos.Select(p => (p.Id, Clamp(p.TakenAt + delta))).ToList();
    }

    /// <summary>平移的差值（对话框里实时显示「+7 小时 58 分」）。</summary>
    public static TimeSpan ShiftDelta(IReadOnlyList<(long Id, DateTime TakenAt)> photos, DateTime newEarliest) =>
        photos.Count == 0 ? TimeSpan.Zero : newEarliest - photos.Min(p => p.TakenAt);

    /// <summary>
    /// 全部设成同一天：从 <paramref name="start"/> 开始，按原来的先后顺序（时间相同按 id）每张隔 1 秒，
    /// 这样时间线上的顺序是确定的。用于扫描的老照片（「这一叠都是 1998 年 8 月的」）。
    /// </summary>
    public static IReadOnlyList<(long Id, DateTime TakenAt)> SameDay(IReadOnlyList<(long Id, DateTime TakenAt)> photos, DateTime start)
    {
        return photos.OrderBy(p => p.TakenAt).ThenBy(p => p.Id)
            .Select((p, i) => (p.Id, Clamp(start.AddSeconds(i))))
            .ToList();
    }

    /// <summary>「+7 小时 58 分」「-3 天 2 小时」「不变」。</summary>
    public static string DescribeDelta(TimeSpan delta)
    {
        if (Math.Abs(delta.TotalMinutes) < 1) return L("不变");
        var sign = delta < TimeSpan.Zero ? "-" : "+";
        var d = delta.Duration();
        var parts = new List<string>();
        if (d.Days >= 365) { parts.Add(L($"{d.Days / 365} 年")); d -= TimeSpan.FromDays(d.Days / 365 * 365); }
        if (d.Days > 0) parts.Add(L($"{d.Days} 天"));
        if (d.Hours > 0) parts.Add(L($"{d.Hours} 小时"));
        if (d.Minutes > 0 && parts.Count < 3) parts.Add(L($"{d.Minutes} 分"));
        return sign + string.Join(" ", parts.Take(3));
    }

    private static readonly DateTime s_min = new(1800, 1, 1);
    private static readonly DateTime s_max = new(2999, 12, 31);

    private static DateTime Clamp(DateTime t) =>
        DateTime.SpecifyKind(t < s_min ? s_min : t > s_max ? s_max : t, DateTimeKind.Unspecified);
}
