using System.Numerics;

namespace SmartPhoto.Core.Memories;

/// <summary>
/// 精选用的一张候选照片（docs/design/memories.md 第 4 节）。
/// <see cref="Width"/> / <see cref="Height"/> 是转正后的；<see cref="Sharpness"/> 和重复项的清晰度同一种算法（原图缩到 1024 的拉普拉斯方差），没算的为 null；
/// <see cref="Phash"/> 是粗 pHash，<see cref="PhashUnusable"/>：纯色、太暗，不可比较；
/// <see cref="TextChars"/> / <see cref="TextArea"/>：文字识别认出的字数、文字框占画面的比例（0–1）；
/// <see cref="FaceShare"/>：人物回忆里这个人的脸框宽度占画面宽度的比例（0–1），别的回忆为 0；
/// <see cref="DocumentScore"/>：场景模型认的「拍文件」的概率（<see cref="DocumentPhotos"/>），没装模型、没算的为 0。
/// </summary>
public sealed record CuratePhoto(
    long Id,
    DateTime TakenAt,
    bool IsFavorite = false,
    bool IsEdited = false,
    bool IsLive = false,
    int Width = 0,
    int Height = 0,
    double? Sharpness = null,
    ulong? Phash = null,
    bool PhashUnusable = false,
    int TextChars = 0,
    double TextArea = 0,
    double FaceShare = 0,
    double DocumentScore = 0)
{
    public bool IsLandscape => Width > Height;
    public long Pixels => (long)Width * Height;
}

/// <summary>精选结果：按拍摄时间排好的照片、封面；后面几个数是给诊断和测试看的。</summary>
public sealed record CuratedMemory(
    IReadOnlyList<long> PhotoIds,
    long? CoverId,
    int Documents,
    int Blurry,
    int Unusable,
    int BurstDuplicates);

/// <summary>
/// 从一个回忆的候选里挑照片（docs/design/memories.md 第 4 节）：去掉拍文件的、糊的、不可比较的；连拍只留一张；
/// 打分；把时间平均分段，每段挑分最高的，开头结尾都有。结果确定（同样的输入挑出同样的照片）。
/// </summary>
public static class MemoryCurator
{
    public sealed record Options
    {
        /// <summary>要挑几张（放映长度定了以后由配乐那边算，第 5 节）。</summary>
        public int TargetCount { get; init; } = 30;
        /// <summary>拍文件、屏幕、票据：认出这么多字，或者文字框占画面这么大。</summary>
        public int DocumentMinChars { get; init; } = 30;
        public double DocumentMinTextArea { get; init; } = 0.25;
        /// <summary>糊的：在这个回忆里清晰度排最后这么多，而且低于全库的下四分位（<see cref="BlurThreshold"/>）。</summary>
        public double BlurBottomShare { get; init; } = 0.15;
        /// <summary>连拍：拍摄时间相差不超过这么多、粗 pHash 距离不超过这么多的算一组（和重复项「相似」一样）。</summary>
        public TimeSpan BurstWindow { get; init; } = TimeSpan.FromSeconds(60);
        public int BurstMaxDistance { get; init; } = 12;
        /// <summary>
        /// 不要连着几张差不多的：和已经挑中的某一张拍摄时间相差不超过 <see cref="VarietyWindow"/>、粗 pHash 距离不超过这么多时不挑
        /// （同一扇门、同一锅菜换个角度拍了好几次，不是连拍但放出来很重复）。宁可少几张。
        /// </summary>
        public int VarietyMaxDistance { get; init; } = 16;
        public TimeSpan VarietyWindow { get; init; } = TimeSpan.FromMinutes(30);
        /// <summary>
        /// 连拍的第二档（重复项「相似」的连拍规则）：3 秒内、距离 ≤ 20 也算连拍。
        /// </summary>
        public TimeSpan BurstShortWindow { get; init; } = TimeSpan.FromSeconds(3);
        public int BurstShortMaxDistance { get; init; } = 20;
        /// <summary>
        /// 「一个时刻」：相邻两张隔不超过这么久的连成一串。每个时刻最多挑一半（至少 2 张）：
        /// 同一个东西换个构图拍了好几张，粗 pHash 分不出来（第 2 步真实数据：同一扇门 1 分钟里 5 张，距离 20–28，和不相干的照片差不多），
        /// 但孩子玩耍那种 3 分钟里几十张的，还是能挑出好几张。
        /// </summary>
        public TimeSpan MomentGap { get; init; } = TimeSpan.FromSeconds(90);
        public double MomentMaxShare { get; init; } = 0.5;
        public int MomentMinCap { get; init; } = 2;
        /// <summary>
        /// 人物回忆（docs/design/person-memories.md 第 4 节）：按「拍的日子」铺开（跨好几年、中间大片空白，按时间平均分会挤在几段里），
        /// 封面挑脸最大的横图。
        /// </summary>
        public bool ForPerson { get; init; }
    }

    /// <summary>
    /// 脸大的加分：脸宽 ≥ 画面的 <see cref="FaceFull"/> 加 1，<see cref="FaceMin"/>–<see cref="FaceFull"/> 之间按比例，更小不加
    /// （合影角落里的小脸）。<see cref="CuratePhoto.FaceShare"/> 为 0（别的回忆）时不加。
    /// </summary>
    public const double FaceMin = 0.05;
    public const double FaceFull = 0.15;

    public static double FaceBonus(double share) => Math.Clamp((share - FaceMin) / (FaceFull - FaceMin), 0, 1);

    /// <summary>精选后至少要有这么多张才放得成一段（10 张约 30 秒）；不够的回忆不出（比如一整天都在拍文件）。</summary>
    public static int MinPhotos(MemoryKind kind) => kind == MemoryKind.OnThisDay ? 8 : 10;

    /// <summary>全库清晰度的下四分位（「糊」的门槛）；值太少时 null（不按清晰度去掉）。</summary>
    public static double? BlurThreshold(IEnumerable<double> librarySharpness)
    {
        var all = librarySharpness.Where(s => s > 0).Order().ToList();
        return all.Count < 20 ? null : all[all.Count / 4];
    }

    public static CuratedMemory Curate(IReadOnlyList<CuratePhoto> candidates, double? blurThreshold, Options? options = null)
    {
        var o = options ?? new Options();
        var sorted = candidates.OrderBy(p => p.TakenAt).ThenBy(p => p.Id).ToList();

        // 1. 去掉
        int documents = 0, unusable = 0, blurry = 0;
        var kept = new List<CuratePhoto>();
        foreach (var p in sorted)
        {
            if (p.TextChars >= o.DocumentMinChars || p.TextArea >= o.DocumentMinTextArea || p.DocumentScore >= DocumentPhotos.Threshold)
            { documents++; continue; }
            if (p.PhashUnusable) { unusable++; continue; }
            kept.Add(p);
        }
        if (blurThreshold is { } threshold)
        {
            var known = kept.Where(p => p.Sharpness is not null).OrderBy(p => p.Sharpness).ThenBy(p => p.Id).ToList();
            int bottom = (int)Math.Floor(known.Count * o.BlurBottomShare);
            var blurIds = known.Take(bottom).Where(p => p.Sharpness < threshold).Select(p => p.Id).ToHashSet();
            blurry = blurIds.Count;
            kept.RemoveAll(p => blurIds.Contains(p.Id));
        }

        // 2. 连拍只留一张
        var reps = new List<CuratePhoto>();
        int burstDuplicates = 0;
        var group = new List<CuratePhoto>();
        foreach (var p in kept)
        {
            if (group.Count > 0 && IsBurstOf(group, p, o)) { group.Add(p); continue; }
            if (group.Count > 0) { reps.Add(Best(group)); burstDuplicates += group.Count - 1; }
            group = [p];
        }
        if (group.Count > 0) { reps.Add(Best(group)); burstDuplicates += group.Count - 1; }

        // 3. 打分
        var sharpRank = Ranks(reps);
        double Score(CuratePhoto p) => 1
            + (p.IsFavorite ? 3 : 0)
            + (p.IsEdited ? 1 : 0)
            + sharpRank.GetValueOrDefault(p.Id, 0.5)
            + (p.IsLandscape ? 0.3 : 0)
            + (p.IsLive ? 0.2 : 0)
            + FaceBonus(p.FaceShare);

        // 4. 铺开时间（不挑和已经挑中的差不多的）
        var picked = Spread(reps, Math.Min(o.TargetCount, reps.Count), Score, o);

        // 5. 封面：横图里分最高的；没有横图用分最高的。人物回忆：脸最大的横图（卡片上一眼认得出是谁）
        Func<CuratePhoto, double> coverKey = o.ForPerson ? p => p.FaceShare : Score;
        var cover = picked.Where(p => p.IsLandscape).OrderByDescending(coverKey).ThenByDescending(Score).ThenBy(p => p.Id).FirstOrDefault()
                    ?? picked.OrderByDescending(coverKey).ThenByDescending(Score).ThenBy(p => p.Id).FirstOrDefault();
        return new CuratedMemory(picked.Select(p => p.Id).ToList(), cover?.Id, documents, blurry, unusable, burstDuplicates);
    }

    /// <summary>和这一组的最后一张时间够近，而且和组里任何一张够像。没有 pHash 的不连。</summary>
    private static bool IsBurstOf(List<CuratePhoto> group, CuratePhoto p, Options o)
    {
        var gap = p.TakenAt - group[^1].TakenAt;
        if (p.Phash is not { } h || gap > o.BurstWindow) return false;
        int max = gap <= o.BurstShortWindow ? Math.Max(o.BurstShortMaxDistance, o.BurstMaxDistance) : o.BurstMaxDistance;
        return group.Any(g => g.Phash is { } gh && BitOperations.PopCount(gh ^ h) <= max);
    }

    /// <summary>连拍里留哪张：收藏 > 编辑过 > 清晰 > 像素多 > 先拍的。</summary>
    private static CuratePhoto Best(List<CuratePhoto> group) => group
        .OrderByDescending(p => p.IsFavorite)
        .ThenByDescending(p => p.IsEdited)
        .ThenByDescending(p => p.Sharpness ?? -1)
        .ThenByDescending(p => p.Pixels)
        .ThenBy(p => p.TakenAt).ThenBy(p => p.Id)
        .First();

    /// <summary>清晰度在这些照片里的排名，0（最糊）到 1（最清楚）；没算的不在里面（打分时当 0.5）。</summary>
    private static Dictionary<long, double> Ranks(List<CuratePhoto> photos)
    {
        var known = photos.Where(p => p.Sharpness is not null).OrderBy(p => p.Sharpness).ThenBy(p => p.Id).ToList();
        var ranks = new Dictionary<long, double>();
        for (int i = 0; i < known.Count; i++) ranks[known[i].Id] = known.Count == 1 ? 1 : (double)i / (known.Count - 1);
        return ranks;
    }

    /// <summary>
    /// 时间段平均分成 n 段，每段挑分最高的一张；没照片的段把名额让出来，按分数从剩下的里补。按拍摄时间排好返回。
    /// 第一段、最后一段一定有照片（第一张、最后一张在里面），所以开头和结尾都会选到。
    /// </summary>
    private static List<CuratePhoto> Spread(List<CuratePhoto> photos, int n, Func<CuratePhoto, double> score, Options o)
    {
        if (n <= 0) return [];
        var picked = new HashSet<long>();
        var result = new List<CuratePhoto>();

        // 分成「时刻」，每个时刻最多挑一半（至少 2 张）
        var momentOf = new Dictionary<long, int>();
        var momentSize = new List<int>();
        for (int i = 0; i < photos.Count; i++)
        {
            if (i == 0 || photos[i].TakenAt - photos[i - 1].TakenAt > o.MomentGap) momentSize.Add(0);
            momentOf[photos[i].Id] = momentSize.Count - 1;
            momentSize[^1]++;
        }
        var momentPicked = new int[momentSize.Count];
        int Cap(int m) => Math.Max(o.MomentMinCap, (int)Math.Ceiling(momentSize[m] * o.MomentMaxShare));

        bool TooSimilar(CuratePhoto p)
        {
            if (momentPicked[momentOf[p.Id]] >= Cap(momentOf[p.Id])) return true;
            return result.Any(r => (p.TakenAt - r.TakenAt).Duration() <= o.VarietyWindow
                                   && p.Phash is { } h && r.Phash is { } rh && BitOperations.PopCount(h ^ rh) <= o.VarietyMaxDistance);
        }
        void Take(CuratePhoto p)
        {
            picked.Add(p.Id);
            result.Add(p);
            momentPicked[momentOf[p.Id]]++;
        }
        IEnumerable<CuratePhoto> ByScore(IEnumerable<CuratePhoto> list) => list.OrderByDescending(score).ThenBy(p => p.TakenAt).ThenBy(p => p.Id);

        var first = photos.Count > 0 ? photos[0].TakenAt : default;
        var span = photos.Count > 0 ? photos[^1].TakenAt - first : TimeSpan.Zero;
        Func<CuratePhoto, int> bucketOf = p => Math.Min(n - 1, (int)((p.TakenAt - first).Ticks / (double)span.Ticks * n));
        if (o.ForPerson)
        {
            // 按拍的日子：日子不比名额多时每天一段，多时按日子的先后平均分成 n 段
            var days = photos.Select(p => p.TakenAt.Date).Distinct().Order().ToList();
            var dayIndex = days.Select((d, i) => (d, i)).ToDictionary(x => x.d, x => x.i);
            bucketOf = p => days.Count <= n ? dayIndex[p.TakenAt.Date] : (int)((long)dayIndex[p.TakenAt.Date] * n / days.Count);
        }
        if ((span > TimeSpan.Zero || o.ForPerson) && photos.Count > n)
        {
            // 每段挑分最高、又和已经挑中的不重复的那张；整段都重复就空着，名额留给下面按分数补
            foreach (var bucket in photos.GroupBy(bucketOf))
            {
                if (ByScore(bucket).FirstOrDefault(p => !TooSimilar(p)) is not { } best) continue;
                Take(best);
            }
        }
        foreach (var p in ByScore(photos.Where(p => !picked.Contains(p.Id))))
        {
            if (result.Count >= n) break;
            if (TooSimilar(p)) continue;
            Take(p);
        }
        return result.OrderBy(p => p.TakenAt).ThenBy(p => p.Id).ToList();
    }
}
