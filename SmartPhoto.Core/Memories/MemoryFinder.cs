namespace SmartPhoto.Core.Memories;

/// <summary>
/// 从图库里找出回忆（docs/design/memories.md 第 3 节）：事件、旅行、那年今天、月度回顾。
/// 只用有真的拍摄时间的照片（不含视频、截屏）。结果确定：同样的输入、同一天，得到同样的回忆和 id。
/// 精选（挑哪几十张）不在这里，见 MemoryCurator。
/// </summary>
public static class MemoryFinder
{
    public sealed record Options
    {
        /// <summary>事件：相邻两张隔这么久就切开。</summary>
        public TimeSpan EventGap { get; init; } = TimeSpan.FromHours(3);
        public int EventMinPhotos { get; init; } = 15;
        /// <summary>旅行：离家这么远的照片所在的日子是「出门的日子」。</summary>
        public double TripMinKm { get; init; } = 50;
        /// <summary>旅行：出门的日子相隔不超过这么多天就连成一趟（中间那天在家拍过照片的不连）。</summary>
        public int TripMaxGapDays { get; init; } = 2;
        /// <summary>旅行要么 ≥ <see cref="TripMinPhotos"/> 张，要么 ≥ <see cref="TripMinDays"/> 天且 ≥ <see cref="TripMinPhotosMultiDay"/> 张（照片太少放不成一段）。</summary>
        public int TripMinDays { get; init; } = 2;
        public int TripMinPhotos { get; init; } = 30;
        public int TripMinPhotosMultiDay { get; init; } = 12;
        /// <summary>月度回顾里有这么大比例的照片属于同一个事件 / 旅行时不出（和那个回忆重复）。</summary>
        public double MonthMaxShareOfOne { get; init; } = 0.8;
        /// <summary>地名查不到时，往外找多远的城市（「成都附近」）。</summary>
        public double NearbyPlaceKm { get; init; } = 100;
        /// <summary>那年今天：今天前后几天。</summary>
        public int OnThisDayWindowDays { get; init; } = 3;
        public int OnThisDayMinPhotos { get; init; } = 8;
        public int MonthMinPhotos { get; init; } = 30;
    }

    /// <param name="today">今天（墙上时间的日期）：那年今天按它算，也只看今天以前的年份。</param>
    /// <param name="home">「家」；null 时用 <see cref="HomeLocator"/> 定（定不了就不出旅行）。</param>
    /// <param name="nearbyPlace">
    /// 一个回忆里的照片都没有地名、但有位置时，按位置往外找的城市名（<c>PlaceGeocoder.LookupNear</c>，范围 <see cref="Options.NearbyPlaceKm"/>）；
    /// 找到了标题写「成都附近」。null 时不找。
    /// </param>
    public static IReadOnlyList<Memory> Find(IReadOnlyList<MemoryPhoto> photos, DateTime today, Options? options = null, GeoPoint? home = null,
        Func<GeoPoint, double, string?>? nearbyPlace = null)
    {
        var o = options ?? new Options();
        var eligible = photos.Where(p => p.HasRealTime && !p.IsVideo && !p.IsScreenshot)
            .OrderBy(p => p.TakenAt).ThenBy(p => p.Id).ToList();
        var result = new List<Memory>();
        if (eligible.Count == 0) return result;

        string? Place(IEnumerable<MemoryPhoto> group) => TopPlace(group) ?? Nearby(group, nearbyPlace, o.NearbyPlaceKm);
        home ??= HomeLocator.Find(eligible);
        var trips = home is { } h ? FindTrips(eligible, h, o, Place) : [];
        var events = FindEvents(eligible, trips, o, Place).ToList();
        result.AddRange(trips);
        result.AddRange(events);
        result.AddRange(FindOnThisDay(eligible, today.Date, o));
        result.AddRange(FindMonths(eligible, o, [.. trips, .. events]));
        return result.OrderByDescending(m => m.Start).ThenBy(m => m.Kind).ThenBy(m => m.Id, StringComparer.Ordinal).ToList();
    }

    /// <summary>照片都没有地名时：用带位置的照片的平均位置往外找城市，「成都附近」。</summary>
    private static string? Nearby(IEnumerable<MemoryPhoto> group, Func<GeoPoint, double, string?>? nearbyPlace, double km)
    {
        if (nearbyPlace is null) return null;
        var located = group.Where(p => p.HasLocation).ToList();
        if (located.Count == 0) return null;
        var center = new GeoPoint(located.Average(p => p.Lat!.Value), located.Average(p => p.Lon!.Value));
        return nearbyPlace(center, km) is { Length: > 0 } name ? name + L("附近") : null;
    }

    // ---------------- 旅行 ----------------

    private static List<Memory> FindTrips(List<MemoryPhoto> photos, GeoPoint home, Options o, Func<IEnumerable<MemoryPhoto>, string?> placeOf)
    {
        bool Away(MemoryPhoto p) => p.HasLocation && home.KmTo(new GeoPoint(p.Lat!.Value, p.Lon!.Value)) >= o.TripMinKm;
        bool AtHome(MemoryPhoto p) => p.HasLocation && !Away(p);

        var byDay = photos.GroupBy(p => p.TakenAt.Date).ToDictionary(g => g.Key, g => g.ToList());
        var awayDays = byDay.Where(kv => kv.Value.Any(Away)).Select(kv => kv.Key).OrderBy(d => d).ToList();
        var homeDays = byDay.Where(kv => kv.Value.Any(AtHome)).Select(kv => kv.Key).ToHashSet();

        // 相隔 ≤ N 天、中间没有在家拍过照片的日子连成一趟
        var spans = new List<(DateTime Start, DateTime End)>();
        foreach (var day in awayDays)
        {
            if (spans.Count > 0)
            {
                var last = spans[^1];
                bool close = (day - last.End).TotalDays <= o.TripMaxGapDays;
                bool homeBetween = Enumerable.Range(1, Math.Max(0, (int)(day - last.End).TotalDays - 1))
                    .Any(i => homeDays.Contains(last.End.AddDays(i)));
                if (close && !homeBetween) { spans[^1] = (last.Start, day); continue; }
            }
            spans.Add((day, day));
        }

        var trips = new List<Memory>();
        foreach (var (start, end) in spans)
        {
            // 这几天里的照片：在家附近拍的（出发前、回来后）不算，没有位置的算
            var inTrip = photos.Where(p => p.TakenAt.Date >= start && p.TakenAt.Date <= end && !AtHome(p)).ToList();
            int days = (int)(end - start).TotalDays + 1;
            bool enough = inTrip.Count >= o.TripMinPhotos || (days >= o.TripMinDays && inTrip.Count >= o.TripMinPhotosMultiDay);
            if (!enough) continue;
            var place = placeOf(inTrip.Where(Away));
            trips.Add(new Memory($"trip:{start:yyyy-MM-dd}..{end:yyyy-MM-dd}", MemoryKind.Trip, start, end.AddDays(1).AddTicks(-1),
                MemoryTitles.Trip(place, start, end), place, inTrip.Select(p => p.Id).ToList()));
        }
        return trips;
    }

    // ---------------- 事件 ----------------

    private static IEnumerable<Memory> FindEvents(List<MemoryPhoto> photos, List<Memory> trips, Options o, Func<IEnumerable<MemoryPhoto>, string?> placeOf)
    {
        var segment = new List<MemoryPhoto>();
        foreach (var p in photos)
        {
            if (segment.Count > 0 && p.TakenAt - segment[^1].TakenAt > o.EventGap)
            {
                if (MakeEvent(segment, trips, o, placeOf) is { } m) yield return m;
                segment = [];
            }
            segment.Add(p);
        }
        if (MakeEvent(segment, trips, o, placeOf) is { } last) yield return last;
    }

    private static Memory? MakeEvent(List<MemoryPhoto> segment, List<Memory> trips, Options o, Func<IEnumerable<MemoryPhoto>, string?> placeOf)
    {
        if (segment.Count < o.EventMinPhotos) return null;
        var start = segment[0].TakenAt;
        var end = segment[^1].TakenAt;
        // 旅行里的日子不再单独出事件
        if (trips.Any(t => start >= t.Start && start <= t.End)) return null;
        var place = placeOf(segment);
        return new Memory($"event:{start:yyyy-MM-ddTHH:mm}", MemoryKind.Event, start, end,
            MemoryTitles.Event(place, start, end), place, segment.Select(p => p.Id).ToList());
    }

    // ---------------- 那年今天 ----------------

    private static IEnumerable<Memory> FindOnThisDay(List<MemoryPhoto> photos, DateTime today, Options o)
    {
        foreach (var year in photos.Select(p => p.TakenAt.Year).Where(y => y < today.Year).Distinct().OrderByDescending(y => y))
        {
            // 2 月 29 日：没有这一天的年份用 2 月 28 日
            var center = new DateTime(year, today.Month, Math.Min(today.Day, DateTime.DaysInMonth(year, today.Month)));
            var from = center.AddDays(-o.OnThisDayWindowDays);
            var to = center.AddDays(o.OnThisDayWindowDays + 1);
            var inWindow = photos.Where(p => p.TakenAt >= from && p.TakenAt < to).ToList();
            if (inWindow.Count < o.OnThisDayMinPhotos) continue;
            yield return new Memory($"onthisday:{year}-{today:MM-dd}", MemoryKind.OnThisDay, inWindow[0].TakenAt, inWindow[^1].TakenAt,
                MemoryTitles.OnThisDay(year, center.Month, center.Day), TopPlace(inWindow), inWindow.Select(p => p.Id).ToList());
        }
    }

    // ---------------- 月度回顾 ----------------

    private static IEnumerable<Memory> FindMonths(List<MemoryPhoto> photos, Options o, List<Memory> others)
    {
        foreach (var g in photos.GroupBy(p => (p.TakenAt.Year, p.TakenAt.Month)))
        {
            if (g.Count() < o.MonthMinPhotos) continue;
            // 这个月基本就是一个事件 / 一趟旅行：和那个回忆重复，不出
            var ids = g.Select(p => p.Id).ToHashSet();
            if (others.Any(m => m.CandidateIds.Count(ids.Contains) >= o.MonthMaxShareOfOne * ids.Count)) continue;
            var list = g.ToList();
            var start = new DateTime(g.Key.Year, g.Key.Month, 1);
            yield return new Memory($"month:{start:yyyy-MM}", MemoryKind.Month, start, start.AddMonths(1).AddTicks(-1),
                MemoryTitles.Month(g.Key.Year, g.Key.Month), TopPlace(list), list.Select(p => p.Id).ToList());
        }
    }

    /// <summary>出现最多的地名（一样多时按名字排，结果固定）；都没有时 null。</summary>
    private static string? TopPlace(IEnumerable<MemoryPhoto> photos) =>
        photos.Where(p => p.Place is { Length: > 0 })
            .GroupBy(p => p.Place!)
            .OrderByDescending(g => g.Count()).ThenBy(g => g.Key, StringComparer.Ordinal)
            .Select(g => g.Key).FirstOrDefault();
}
