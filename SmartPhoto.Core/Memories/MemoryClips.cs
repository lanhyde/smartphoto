using SmartPhoto.Core.Video;

namespace SmartPhoto.Core.Memories;

/// <summary>回忆时间里的一段视频（候选）：拍摄时间、时长（秒）、收藏。</summary>
public sealed record ClipCandidate(long Id, DateTime TakenAt, double DurationSec, bool IsFavorite = false);

/// <summary>放映单的一项：照片（占 1 个位置），或视频片段（占 1 或 2 个位置）。</summary>
public sealed record ShowItem(long Id, bool IsClip = false, int Slots = 1);

/// <summary>
/// 回忆里的视频片段（docs/design/memory-clips.md 第 3、4 节）：挑哪几段视频、占几个位置、和照片按时间合起来、从第几秒开始放。
/// 都是纯计算；视频的时长从数据库来，不读视频文件。
/// </summary>
public static class MemoryClips
{
    /// <summary>一个回忆最多几段。</summary>
    public const int MaxClips = 4;

    /// <summary>片段一共占的位置不超过全部位置的这么多。</summary>
    public const double MaxShare = 0.25;

    /// <summary>开头、结尾各让开这么多秒（按下录制、停止时手抖）。</summary>
    public const double EdgeSec = 0.5;

    /// <summary>
    /// 同一处连拍：从一组的第一段算起这么久以内拍的视频算一组，只挑一段（同一处的夕阳拍了三段 4–7 秒的，放出来几乎一样）。
    /// 从第一段算、不是相邻两段之间算：一晚上每隔一两分钟拍一段时，不会整晚连成一组。
    /// </summary>
    public static readonly TimeSpan BurstWindow = TimeSpan.FromMinutes(3);

    /// <summary>
    /// 回忆时间里能挑的视频（第 1 节第 1 条）：有真的拍摄时间、不是录屏、拍摄时间在回忆的开始和结束之间（含两头），按时间排好。
    /// 人物 / 宠物回忆没有（视频里没有认人，第 10 节第 4 条）。<paramref name="photos"/> 里不是视频的不看；
    /// 实况照片的那半个视频、私密相册里的本来就不在图库的照片里。
    /// </summary>
    public static IReadOnlyList<MemoryPhoto> VideosIn(Memory memory, IEnumerable<MemoryPhoto> photos)
    {
        if (PersonMemoryFinder.IsPersonKind(memory.Kind)) return [];
        return photos.Where(p => p.IsVideo && p.HasRealTime && !p.IsScreenshot && p.TakenAt >= memory.Start && p.TakenAt <= memory.End)
            .OrderBy(p => p.TakenAt).ThenBy(p => p.Id)
            .ToList();
    }

    /// <summary>
    /// 这段视频能占几个位置：够 2 个位置（再加淡出的 <see cref="ShowFrames.SlideFade"/> 秒，淡出时片段还在放）就占 2 个，
    /// 够 1 个就占 1 个，再短不用（0）。
    /// </summary>
    public static int SlotsFor(double durationSec, double slotSec)
    {
        if (slotSec <= 0) return 0;
        if (durationSec >= 2 * slotSec + ShowFrames.SlideFade - 1e-9) return 2;
        if (durationSec >= slotSec + ShowFrames.SlideFade - 1e-9) return 1;
        return 0;
    }

    /// <summary>
    /// 一共 <paramref name="totalSlots"/> 个位置时，片段最多能占几个：四分之一（向下取整）。
    /// </summary>
    public static int SlotBudget(int totalSlots) => Math.Max(0, (int)Math.Floor(totalSlots * MaxShare + 1e-9));

    /// <summary>
    /// 从回忆时间里的视频挑几段（第 3 节）：同一处连拍的（<see cref="BurstWindow"/>）只留一段（够 2 个位置的、收藏的、长的优先），
    /// 再按时间平均挑（开头、中间、结尾各有），每段占 2 个位置，
    /// 一共不超过 <see cref="SlotBudget"/> 个位置、不超过 <see cref="MaxClips"/> 段（预算按 2 个位置一段算段数，
    /// 剩下 1 个位置时最后一段只占 1 个）。按拍摄时间排好返回。结果确定。
    /// </summary>
    /// <param name="maxClips">最多几段（年度回顾一年有很多章，不止 <see cref="MaxClips"/> 段）。</param>
    public static IReadOnlyList<ShowItem> Pick(IReadOnlyList<ClipCandidate> videos, double slotSec, int totalSlots, int maxClips = MaxClips)
    {
        int budget = SlotBudget(totalSlots);
        var usable = OnePerBurst(videos.Select(v => (Video: v, Slots: SlotsFor(v.DurationSec, slotSec)))
            .Where(x => x.Slots > 0)
            .OrderBy(x => x.Video.TakenAt).ThenBy(x => x.Video.Id)
            .ToList());
        if (budget <= 0 || usable.Count == 0) return [];

        int count = Math.Min(Math.Min(maxClips, usable.Count), Math.Max(1, budget / 2));
        // 分数：够 2 个位置的优先，收藏的优先
        double Score((ClipCandidate Video, int Slots) x) => x.Slots + (x.Video.IsFavorite ? 1 : 0);
        IEnumerable<(ClipCandidate Video, int Slots)> ByScore(IEnumerable<(ClipCandidate Video, int Slots)> list) =>
            list.OrderByDescending(Score).ThenBy(x => x.Video.TakenAt).ThenBy(x => x.Video.Id);

        var picked = new List<(ClipCandidate Video, int Slots)>();
        if (usable.Count > count)
        {
            // 时间平均分成 count 段，每段挑分最高的；空的段把名额让给下面按分数补
            var first = usable[0].Video.TakenAt;
            double span = (usable[^1].Video.TakenAt - first).Ticks;
            int BucketOf((ClipCandidate Video, int Slots) x) =>
                span <= 0 ? 0 : Math.Min(count - 1, (int)((x.Video.TakenAt - first).Ticks / span * count));
            foreach (var bucket in usable.GroupBy(BucketOf).OrderBy(g => g.Key))
                picked.Add(ByScore(bucket).First());
        }
        foreach (var x in ByScore(usable.Where(u => !picked.Contains(u))))
        {
            if (picked.Count >= count) break;
            picked.Add(x);
        }

        // 超出预算：从最短的开始改成占 1 个位置，还不够就去掉
        var result = picked.Select(x => new ShowItem(x.Video.Id, true, x.Slots)).ToList();
        var duration = picked.ToDictionary(x => x.Video.Id, x => x.Video.DurationSec);
        FitBudget(result, budget, duration);
        var order = picked.ToDictionary(x => x.Video.Id, x => (x.Video.TakenAt, x.Video.Id));
        return result.OrderBy(c => order[c.Id]).ToList();
    }

    /// <summary>同一处连拍的一组（从这组第一段起 <see cref="BurstWindow"/> 以内）只留一段：够 2 个位置的、收藏的、长的、早的优先。按时间排好的进、按时间排好的出。</summary>
    private static List<(ClipCandidate Video, int Slots)> OnePerBurst(List<(ClipCandidate Video, int Slots)> sorted)
    {
        var result = new List<(ClipCandidate Video, int Slots)>();
        for (int i = 0; i < sorted.Count;)
        {
            var first = sorted[i].Video.TakenAt;
            int j = i;
            while (j < sorted.Count && sorted[j].Video.TakenAt - first <= BurstWindow) j++;
            result.Add(sorted.Skip(i).Take(j - i)
                .OrderByDescending(x => x.Slots + (x.Video.IsFavorite ? 1 : 0)).ThenByDescending(x => x.Video.DurationSec)
                .ThenBy(x => x.Video.TakenAt).ThenBy(x => x.Video.Id)
                .First());
            i = j;
        }
        return result;
    }

    /// <summary>
    /// 精选的照片和挑好的片段按拍摄时间合成放映单。照片比预想的少时（精选不出那么多），片段也跟着少：
    /// 片段的位置不超过全部位置的四分之一（<c>片段位置 × 3 ≤ 照片张数</c>）。
    /// </summary>
    public static IReadOnlyList<ShowItem> Merge(IReadOnlyList<(long Id, DateTime TakenAt)> photos,
        IReadOnlyList<(ShowItem Clip, DateTime TakenAt, double DurationSec)> clips)
    {
        var kept = clips.Select(c => c.Clip).ToList();
        int budget = photos.Count / 3;   // c ≤ (p + c) / 4  ⇔  3c ≤ p
        FitBudget(kept, budget, clips.ToDictionary(c => c.Clip.Id, c => c.DurationSec));
        var keptIds = kept.ToDictionary(c => c.Id);
        return photos.Select(p => (Item: new ShowItem(p.Id), p.TakenAt))
            .Concat(clips.Where(c => keptIds.ContainsKey(c.Clip.Id)).Select(c => (Item: keptIds[c.Clip.Id], c.TakenAt)))
            .OrderBy(x => x.TakenAt).ThenBy(x => x.Item.Id)
            .Select(x => x.Item)
            .ToList();
    }

    /// <summary>
    /// 放的时候按存好的 id（照片和视频按时间排好）排出放映单：视频按现在每个位置几秒重新算占几个位置
    /// （换了情绪、音乐，位置长短变了），不够 1 个位置的不放。<paramref name="videoDurationSec"/>：是视频就返回时长，照片返回 null。
    /// </summary>
    public static IReadOnlyList<ShowItem> Build(IEnumerable<long> ids, Func<long, double?> videoDurationSec, double slotSec)
    {
        var items = new List<ShowItem>();
        foreach (var id in ids)
        {
            if (videoDurationSec(id) is not { } d) { items.Add(new ShowItem(id)); continue; }
            int slots = SlotsFor(d, slotSec);
            if (slots > 0) items.Add(new ShowItem(id, true, slots));
        }
        return items;
    }

    /// <summary>
    /// 片段从视频的第几秒开始放（第 4 节）：视频的 1/3 处；放不下 <paramref name="clipSec"/> 秒（短视频）就往前挪，
    /// 让它在结尾前 <see cref="EdgeSec"/> 秒放完；最早从 <see cref="EdgeSec"/> 开始（视频太短时从 0 开始，放到哪儿算哪儿）。
    /// <paramref name="clipSec"/> 要算上淡出的时间（这一张放多久 + <see cref="ShowFrames.SlideFade"/>）。
    /// </summary>
    public static double StartSec(double videoSec, double clipSec)
    {
        double start = videoSec / 3;
        start = Math.Min(start, videoSec - EdgeSec - clipSec);
        start = Math.Max(start, Math.Min(EdgeSec, videoSec - clipSec));
        return Math.Max(0, start);
    }

    /// <summary>片段一共的位置超过 <paramref name="budget"/> 时：从最短的视频开始，2 个位置改成 1 个；都是 1 个了还超就去掉最短的。</summary>
    private static void FitBudget(List<ShowItem> clips, int budget, IReadOnlyDictionary<long, double> duration)
    {
        while (clips.Sum(c => c.Slots) > budget)
        {
            var shortest = clips.OrderBy(c => duration[c.Id]).ThenByDescending(c => c.Id);
            if (shortest.FirstOrDefault(c => c.Slots == 2) is { } two)
                clips[clips.IndexOf(two)] = two with { Slots = 1 };
            else
                clips.Remove(shortest.First());
        }
    }
}
