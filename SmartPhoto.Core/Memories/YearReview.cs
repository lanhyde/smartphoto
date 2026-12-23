using System.Globalization;
using System.Text.Json;
using System.Text.Json.Serialization;

namespace SmartPhoto.Core.Memories;

/// <summary>年度回顾的一章是什么（docs/design/year-review.md 第 3 节）。</summary>
public enum YearChapterKind { Trip, Event, Daily }

/// <summary>
/// 一章：回忆页上的一次旅行、一个事件，或者剩下的某个月的「日常」。<see cref="PhotoIds"/> 按拍摄时间排好；
/// <see cref="Caption"/> 是这一章第一张出现时左下角的那行字，null = 不单出（只写日期的事件和同一个月的上一章合用一行，第 10 节第 7 条）。
/// </summary>
public sealed record YearChapter(YearChapterKind Kind, DateTime Start, DateTime End, string? Caption, IReadOnlyList<long> PhotoIds);

/// <summary>放映时要用的：章节字幕（从哪个时刻起出哪一行）和结尾卡的数。存在 memories 表的 details 列（JSON）。</summary>
public sealed record YearDetails(int Year, int Photos, int Trips, int Events, IReadOnlyList<YearCaption> Captions)
{
    // 类型信息用源生成器给（Release 裁剪后不能靠反射）
    private static readonly JsonSerializerOptions s_json = new()
    {
        PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
        TypeInfoResolver = YearReviewJsonContext.Default,
    };

    public string ToJson() => JsonSerializer.Serialize(this, (System.Text.Json.Serialization.Metadata.JsonTypeInfo<YearDetails>)s_json.GetTypeInfo(typeof(YearDetails)));

    /// <summary>读不出来（空的、坏的）返回 null。</summary>
    public static YearDetails? FromJson(string? json)
    {
        if (string.IsNullOrWhiteSpace(json)) return null;
        try { return JsonSerializer.Deserialize(json, (System.Text.Json.Serialization.Metadata.JsonTypeInfo<YearDetails>)s_json.GetTypeInfo(typeof(YearDetails))); }
        catch (JsonException) { return null; }
    }
}

/// <summary>一行章节字幕：拍摄时间 ≥ <see cref="Start"/> 的第一张出现时淡入。</summary>
public sealed record YearCaption(DateTime Start, string Text);

/// <summary>
/// 年度回顾（docs/design/year-review.md）：哪些年有、分章节、按章节分名额、每章精选、章节字幕和结尾卡。
/// 这里只有规则（不读数据库），<see cref="MemoryAnalyzer"/> 调。
/// </summary>
public static class YearReview
{
    /// <summary>一年里有真的拍摄时间的照片（不算截屏、视频、拍文件的）至少这么多张……</summary>
    public const int MinPhotos = 100;
    /// <summary>……而且至少这么多个月里有照片。</summary>
    public const int MinMonths = 3;
    /// <summary>比这少的章并到同一个月的日常里。</summary>
    public const int MinChapterPhotos = 5;
    public const double TripWeight = 1.5;
    public const double DailyWeight = 0.6;
    public const int TripMinSlots = 3;
    /// <summary>放完整首曲子，最长这么多秒（第 4 节）。</summary>
    public const double MaxShowSec = 210;
    /// <summary>结尾卡停这么久。</summary>
    public const double EndCardSec = 3;
    /// <summary>配乐只从放完整首有这么多个位置以上的曲子里挑（第 10 节第 6 条）。</summary>
    public const int MinTrackSlots = 50;

    public static string Id(int year) => FormattableString.Invariant($"year:{year}");

    /// <summary>年度回顾算的照片：有真的拍摄时间、不是视频、不是截屏、不是拍文件的。</summary>
    public static bool Counts(MemoryPhoto p, Func<long, bool>? isDocument = null) =>
        p.HasRealTime && !p.IsVideo && !p.IsScreenshot && !(isDocument?.Invoke(p.Id) ?? false);

    /// <summary>
    /// 哪些年有（第 2 节）：照片 ≥ <see cref="MinPhotos"/> 张、至少 <see cref="MinMonths"/> 个月有照片。
    /// 去年和更早的都有；今年的从 12 月 1 日起才有；以后的年份（时间设错的照片）不出。新的在前。
    /// </summary>
    public static IReadOnlyList<int> Years(IEnumerable<MemoryPhoto> photos, DateTime today, Func<long, bool>? isDocument = null) =>
        photos.Where(p => Counts(p, isDocument))
            .GroupBy(p => p.TakenAt.Year)
            .Where(g => g.Key < today.Year || (g.Key == today.Year && today.Month == 12))
            .Where(g => g.Count() >= MinPhotos && g.Select(p => p.TakenAt.Month).Distinct().Count() >= MinMonths)
            .Select(g => g.Key)
            .OrderByDescending(y => y)
            .ToList();

    /// <summary>
    /// 分章节（第 3 节第 1 条）：这一年里的旅行、事件（<paramref name="tripsAndEvents"/>，回忆页找出来的）各一章，
    /// 剩下的照片按月份每月一章日常；照片不到 <see cref="MinChapterPhotos"/> 张的章并到同一个月的日常（没有就并到时间上最近的日常，
    /// 再没有就并到最近的一章）。跨年的旅行按每张照片的日期分到两年里。按时间排好，字幕也定好。
    /// </summary>
    public static IReadOnlyList<YearChapter> Chapters(int year, IEnumerable<MemoryPhoto> photos, IEnumerable<Memory> tripsAndEvents,
        Func<long, bool>? isDocument = null)
    {
        var inYear = photos.Where(p => p.TakenAt.Year == year && Counts(p, isDocument)).ToDictionary(p => p.Id);
        var used = new HashSet<long>();
        var parts = new List<Part>();
        foreach (var m in tripsAndEvents.Where(m => m.Kind is MemoryKind.Trip or MemoryKind.Event)
                     .OrderBy(m => m.Start).ThenBy(m => m.Id, StringComparer.Ordinal))
        {
            var ps = m.CandidateIds.Where(id => inYear.ContainsKey(id) && used.Add(id)).Select(id => inYear[id]).ToList();
            if (ps.Count == 0) continue;
            parts.Add(new Part(m.Kind == MemoryKind.Trip ? YearChapterKind.Trip : YearChapterKind.Event, m.Place, ps));
        }
        foreach (var g in inYear.Values.Where(p => !used.Contains(p.Id)).GroupBy(p => p.TakenAt.Month))
            parts.Add(new Part(YearChapterKind.Daily, null, [.. g]));

        // 太小的章并掉：先并事件、旅行，再并日常（日常并到别的月份的日常）
        foreach (var small in parts.Where(p => p.Photos.Count < MinChapterPhotos)
                     .OrderBy(p => p.Kind == YearChapterKind.Daily).ThenBy(p => p.Start).ToList())
        {
            var target = parts.Where(p => p != small && p.Kind == YearChapterKind.Daily)
                             .OrderBy(p => p.Start.Month == small.Start.Month ? 0 : 1).ThenBy(p => Gap(p, small)).ThenBy(p => p.Start)
                             .FirstOrDefault()
                         ?? parts.Where(p => p != small).OrderBy(p => Gap(p, small)).ThenBy(p => p.Start).FirstOrDefault();
            if (target is null) continue;
            target.Photos.AddRange(small.Photos);
            parts.Remove(small);
        }

        var result = new List<YearChapter>();
        foreach (var p in parts.OrderBy(p => p.Start).ThenBy(p => p.Kind))
        {
            var ids = p.Photos.OrderBy(x => x.TakenAt).ThenBy(x => x.Id).Select(x => x.Id).ToList();
            var start = p.Start;
            var end = p.Photos.Max(x => x.TakenAt);
            string? caption = p.Kind switch
            {
                YearChapterKind.Trip => L($"{start.Month}月 · {(p.Place is { } tp ? tp + L("之旅") : L("旅行"))}"),
                YearChapterKind.Event when p.Place is { } ep => L($"{start.Month}月 · {ep}"),
                YearChapterKind.Event => result.Count > 0 && result[^1].Start.Month == start.Month ? null : L($"{start.Month}月{start.Day}日"),
                _ => L($"{start.Month}月"),
            };
            result.Add(new YearChapter(p.Kind, start, end, caption, ids));
        }
        return result;
    }

    private static double Gap(Part a, Part b) => Math.Abs((a.Start - b.Start).TotalDays);

    private sealed class Part(YearChapterKind kind, string? place, List<MemoryPhoto> photos)
    {
        public YearChapterKind Kind { get; } = kind;
        public string? Place { get; } = place;
        public List<MemoryPhoto> Photos { get; } = photos;
        public DateTime Start => Photos.Min(p => p.TakenAt);
    }

    /// <summary>一章的权重：照片数的平方根，旅行 × <see cref="TripWeight"/>，日常 × <see cref="DailyWeight"/>。</summary>
    public static double Weight(YearChapterKind kind, int photos) =>
        Math.Sqrt(photos) * kind switch { YearChapterKind.Trip => TripWeight, YearChapterKind.Daily => DailyWeight, _ => 1 };

    /// <summary>一章最少几张：旅行 <see cref="TripMinSlots"/>，别的 1；不超过照片数。</summary>
    public static int MinSlots(YearChapterKind kind, int photos) => Math.Min(photos, kind == YearChapterKind.Trip ? TripMinSlots : 1);

    /// <summary>
    /// 分名额（第 3 节第 2 条）：先给每章最少的，剩下的按权重的比例（最大余数法），每章不超过 <c>Cap</c>。
    /// 加起来 = min(<paramref name="slots"/>, 全部的 Cap)。最少的加起来就超过位置数时，按权重从大到小给到位置用完为止。
    /// </summary>
    public static int[] Allocate(IReadOnlyList<(double Weight, int Min, int Cap)> chapters, int slots)
    {
        int n = chapters.Count;
        var q = new int[n];
        if (n == 0 || slots <= 0) return q;
        var order = Enumerable.Range(0, n).OrderByDescending(i => chapters[i].Weight).ThenBy(i => i).ToList();
        int left = slots;
        foreach (int i in order)
        {
            int give = Math.Min(left, Math.Min(chapters[i].Min, chapters[i].Cap));
            q[i] = give; left -= give;
        }
        while (left > 0)
        {
            var open = Enumerable.Range(0, n).Where(i => q[i] < chapters[i].Cap).ToList();
            if (open.Count == 0) break;
            double wsum = open.Sum(i => chapters[i].Weight);
            if (wsum <= 0) { foreach (int i in open) { if (left == 0) break; q[i]++; left--; } continue; }
            // 每章按比例该有的总数（已经给的 + 剩下的按权重分），先给整数部分，再按余数从大到小一张一张给
            int total = open.Sum(i => q[i]) + left;
            var exact = open.ToDictionary(i => i, i => total * chapters[i].Weight / wsum);
            int given = 0;
            foreach (int i in open)
            {
                int want = Math.Min(chapters[i].Cap, (int)Math.Floor(exact[i] + 1e-9));
                int add = Math.Min(left - given, Math.Max(0, want - q[i]));
                q[i] += add; given += add;
            }
            left -= given;
            foreach (int i in open.OrderByDescending(i => exact[i] - Math.Floor(exact[i] + 1e-9)).ThenByDescending(i => chapters[i].Weight).ThenBy(i => i))
            {
                if (left == 0) break;
                if (q[i] < chapters[i].Cap) { q[i]++; left--; }
            }
            if (given == 0 && left > 0 && open.All(i => q[i] >= chapters[i].Cap)) break;
        }
        return q;
    }

    /// <summary>
    /// 每章精选（第 3 节第 3 条）：先按 <see cref="Allocate"/> 分名额，<paramref name="curate"/>（第几章、要几张）挑；
    /// 有的章挑不够（照片少、连拍多），差的名额再按权重分给挑够了、还有照片的章，重挑。返回每章挑中的（按时间）。
    /// </summary>
    public static IReadOnlyList<IReadOnlyList<long>> Pick(IReadOnlyList<YearChapter> chapters, int slots, Func<int, int, IReadOnlyList<long>> curate)
    {
        int n = chapters.Count;
        var caps = chapters.Select(c => c.PhotoIds.Count).ToArray();
        var picks = new IReadOnlyList<long>[n];
        var quota = Allocate(Spec(), slots);
        var done = new int[n];
        Array.Fill(done, -1);
        for (int round = 0; round < 4; round++)
        {
            for (int i = 0; i < n; i++)
                if (done[i] != quota[i]) { picks[i] = quota[i] <= 0 ? [] : curate(i, quota[i]); done[i] = quota[i]; }
            int got = picks.Sum(p => p.Count);
            if (got >= Math.Min(slots, caps.Sum())) break;
            // 挑不够的章：以后就按挑出来的张数（再多也挑不出来）
            bool changed = false;
            for (int i = 0; i < n; i++)
                if (picks[i].Count < quota[i]) { caps[i] = picks[i].Count; changed = true; }
            if (!changed) break;
            var next = Allocate(Spec(), slots);
            if (next.SequenceEqual(quota)) break;
            quota = next;
        }
        return picks;

        List<(double, int, int)> Spec() => [.. chapters.Select((c, i) => (Weight(c.Kind, c.PhotoIds.Count), Math.Min(MinSlots(c.Kind, c.PhotoIds.Count), caps[i]), caps[i]))];
    }

    /// <summary>
    /// 一段视频属于哪一章：时间落在某次旅行、某个事件第一张和最后一张之间的算那一章；不然算同一个月的日常；
    /// 再没有就算开始时间最近的一章。没有章返回 -1。
    /// </summary>
    public static int ChapterOf(DateTime t, IReadOnlyList<YearChapter> chapters)
    {
        int best = -1;
        for (int i = 0; i < chapters.Count; i++)
            if (chapters[i].Kind != YearChapterKind.Daily && t >= chapters[i].Start && t <= chapters[i].End) return i;
        for (int i = 0; i < chapters.Count; i++)
            if (chapters[i].Kind == YearChapterKind.Daily && chapters[i].Start.Month == t.Month) return i;
        double bestGap = double.MaxValue;
        for (int i = 0; i < chapters.Count; i++)
        {
            double gap = Math.Abs((chapters[i].Start - t).TotalSeconds);
            if (gap < bestGap) { bestGap = gap; best = i; }
        }
        return best;
    }

    /// <summary>
    /// 视频片段每章最多一段（第 3 节第 4 条）：每章留一段（够 2 个位置的、收藏的、长的、早的优先，不够 1 个位置的不要），
    /// 再交给 <see cref="MemoryClips.Pick"/> 按四分之一的预算挑。按时间排好。
    /// </summary>
    public static IReadOnlyList<ClipCandidate> OneClipPerChapter(IEnumerable<ClipCandidate> videos, IReadOnlyList<YearChapter> chapters, double slotSec) =>
        videos.Select(v => (Video: v, Slots: MemoryClips.SlotsFor(v.DurationSec, slotSec), Chapter: ChapterOf(v.TakenAt, chapters)))
            .Where(x => x.Slots > 0 && x.Chapter >= 0)
            .GroupBy(x => x.Chapter)
            .Select(g => g.OrderByDescending(x => x.Slots + (x.Video.IsFavorite ? 1 : 0)).ThenByDescending(x => x.Video.DurationSec)
                .ThenBy(x => x.Video.TakenAt).ThenBy(x => x.Video.Id).First().Video)
            .OrderBy(v => v.TakenAt).ThenBy(v => v.Id)
            .ToList();

    /// <summary>
    /// 放映时每一张要不要出字幕：拍摄时间 ≥ 某一行的 <see cref="YearCaption.Start"/>、而且在下一行开始之前的第一张出那一行。
    /// 那一章的照片一张都没放（被「不要这张」去掉了）就不出。返回和 <paramref name="shownTimes"/> 一样长。
    /// </summary>
    public static string?[] CaptionsFor(IReadOnlyList<DateTime> shownTimes, IReadOnlyList<YearCaption> captions)
    {
        var result = new string?[shownTimes.Count];
        var sorted = captions.OrderBy(c => c.Start).ToList();
        for (int k = 0; k < sorted.Count; k++)
        {
            var from = sorted[k].Start;
            var until = k + 1 < sorted.Count ? sorted[k + 1].Start : DateTime.MaxValue;
            for (int i = 0; i < shownTimes.Count; i++)
                if (shownTimes[i] >= from && shownTimes[i] < until) { result[i] ??= sorted[k].Text; break; }
        }
        return result;
    }

    /// <summary>结尾卡：「2019年 · 3,552 张照片 · 1 次旅行 · 10 个事件」，是 0 的那项不写。</summary>
    public static string EndCard(YearDetails d)
    {
        var parts = new List<string> { L($"{d.Year}年"), L($"{d.Photos:N0} 张照片") };
        if (d.Trips > 0) parts.Add(L($"{d.Trips} 次旅行"));
        if (d.Events > 0) parts.Add(L($"{d.Events} 个事件"));
        return string.Join(" · ", parts);
    }
}

[JsonSerializable(typeof(YearDetails))]
internal sealed partial class YearReviewJsonContext : JsonSerializerContext;
