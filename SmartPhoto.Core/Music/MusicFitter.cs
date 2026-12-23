namespace SmartPhoto.Core.Music;

/// <summary>
/// 放映的时间表（秒，从音乐开头算）：先放标题卡，第 i 张照片（或视频片段）从 <see cref="SlideStarts"/>[i] 开始；
/// 片段占 2 个（或 1 个）照片的位置（docs/design/memory-clips.md 第 3 节），所以相邻两张的间隔可以是 1 或 2 个位置；
/// <see cref="EndSec"/> 结束（在乐句边界上），最后 <see cref="FadeOutSec"/> 秒淡出音乐。
/// </summary>
public sealed record ShowTimeline(double TitleSec, IReadOnlyList<double> SlideStarts, double EndSec, double FadeOutSec)
{
    /// <summary>结尾卡（年度回顾，docs/design/year-review.md 第 4 节）从这时开始放到结束；null = 没有结尾卡。</summary>
    public double? EndCardSec { get; init; }

    /// <summary>几张（照片和片段都算一张，片段占几个位置都只算一张）。</summary>
    public int PhotoCount => SlideStarts.Count;

    /// <summary>第 i 张放多久（最后一张放到结束）。</summary>
    public double DurationOf(int i) => (i + 1 < SlideStarts.Count ? SlideStarts[i + 1] : EndCardSec ?? EndSec) - SlideStarts[i];

    /// <summary>放到 <paramref name="sec"/> 秒时该显示哪一张：-1 = 还在标题卡；结束以后是最后一张。</summary>
    public int SlotAt(double sec)
    {
        int i = -1;
        while (i + 1 < SlideStarts.Count && SlideStarts[i + 1] <= sec + 1e-6) i++;
        return i;
    }

    /// <summary><paramref name="sec"/> 秒以后下一个时间点：下一张开始、开始淡出、结束；都过了返回 null。</summary>
    public double? NextEventAfter(double sec)
    {
        double? best = null;
        void Consider(double t) { if (t > sec + 1e-6 && (best is null || t < best)) best = t; }
        foreach (var s in SlideStarts) Consider(s);
        if (EndCardSec is { } card) Consider(card);
        Consider(FadeStartSec);
        Consider(EndSec);
        return best;
    }

    /// <summary>音乐开始淡出的时间。</summary>
    public double FadeStartSec => EndSec - FadeOutSec;
}

/// <summary>
/// 把照片排到音乐上（docs/design/memories.md 5.2）：每张停 1 或 2 个小节（让每张 2–4 秒左右），换片落在拍子上；
/// 总长度在乐句（4 小节）边界结束、淡出；默认 60–90 秒。不知道节拍的音乐（自己的文件、Spotify）按固定时长。
/// </summary>
public static class MusicFitter
{
    public sealed record Options
    {
        public double MinSlideSec { get; init; } = 2.0;
        public double MaxSlideSec { get; init; } = 4.5;
        public double TitleMinSec { get; init; } = 2.0;
        public double MaxTotalSec { get; init; } = 90;
        public double FadeOutSec { get; init; } = 2.0;
        /// <summary>不知道节拍时每张几秒。</summary>
        public double FallbackSlideSec { get; init; } = 3.0;
        public int BarsPerPhrase { get; init; } = 4;
        /// <summary>最后一张后面的结尾卡停几秒（年度回顾 3 秒）；0 = 没有。</summary>
        public double EndCardSec { get; init; }
        /// <summary>节拍可信度低于这个的曲子按固定时长换片（自由速度的钢琴曲、拍子不清楚的管弦乐：踩不准拍子比不踩更难看）。</summary>
        public double MinBeatConfidence { get; init; } = 2.5;
    }

    /// <summary>年度回顾：放完整首（最长 3.5 分钟），最后有结尾卡（docs/design/year-review.md 第 4 节）。</summary>
    public static Options YearReview { get; } = new()
    {
        MaxTotalSec = Memories.YearReview.MaxShowSec,
        EndCardSec = Memories.YearReview.EndCardSec,
    };

    /// <summary>这种回忆放映用的设置。</summary>
    public static Options For(Memories.MemoryKind kind) => kind == Memories.MemoryKind.Year ? YearReview : new Options();

    /// <summary>这首能不能按拍子排（有 BPM、节拍可信）。</summary>
    public static bool HasReliableBeat([System.Diagnostics.CodeAnalysis.NotNullWhen(true)] MusicTrack? track, Options? options = null) =>
        track is { Bpm: > 0 } t && (t.BeatConfidence <= 0 || t.BeatConfidence >= (options ?? new Options()).MinBeatConfidence);

    /// <summary>每张停几拍（1 小节、2 小节或半小节），让每张在 2–4.5 秒之间。</summary>
    public static int BeatsPerSlide(MusicTrack track, Options? options = null)
    {
        var o = options ?? new Options();
        double bar = track.BarSec;
        if (bar < o.MinSlideSec) return track.BeatsPerBar * 2;        // 快歌：2 小节
        if (bar > o.MaxSlideSec) return Math.Max(1, track.BeatsPerBar / 2);   // 很慢的歌：半小节
        return track.BeatsPerBar;
    }

    /// <summary>
    /// 这首曲子最多有几个位置（总长 ≤ 最长、不超过曲子本身、在乐句边界结束）。一张照片占 1 个，视频片段占 1 或 2 个。
    /// 精选前先问它，再按这个数挑（片段占掉的位置少挑照片）。
    /// </summary>
    public static int MaxSlots(MusicTrack track, Options? options = null)
    {
        var o = options ?? new Options();
        return HasReliableBeat(track, o) ? Fit(track, RawMaxPhotos(track, o), o).PhotoCount : FitFixed(int.MaxValue, _ => 1, o, track.DurationSec).PhotoCount;
    }

    /// <summary>全是照片时最多几张（= <see cref="MaxSlots"/>）。</summary>
    public static int MaxPhotos(MusicTrack track, Options? options = null) => MaxSlots(track, options);

    /// <summary>
    /// 一个位置几秒（按拍子：<see cref="BeatsPerSlide"/> 拍；不知道节拍：<see cref="Options.FallbackSlideSec"/>）。<paramref name="track"/> 为 null = 自己的音乐。
    /// 挑视频片段时用：片段要占几个位置看视频够不够长。
    /// </summary>
    public static double SlotSec(MusicTrack? track, Options? options = null)
    {
        var o = options ?? new Options();
        return HasReliableBeat(track, o) ? BeatsPerSlide(track, o) * track.BeatSec : o.FallbackSlideSec;
    }

    private static int RawMaxPhotos(MusicTrack track, Options o)
    {
        double slide = BeatsPerSlide(track, o) * track.BeatSec;
        double title = TitleSec(track, o);
        double limit = Math.Min(o.MaxTotalSec, track.DurationSec - o.FadeOutSec);
        return Math.Max(1, (int)Math.Floor((limit - title - o.EndCardSec) / slide));
    }

    /// <summary>
    /// 排时间表。照片比 <see cref="MaxPhotos"/> 多时只放前面那么多张（调用方应该先按 MaxPhotos 精选）。
    /// <paramref name="track"/> 为 null 或没有节拍（自己的音乐）时按固定时长，<paramref name="musicLengthSec"/> 是那首的长度（不知道就不限）。
    /// </summary>
    public static ShowTimeline Fit(MusicTrack? track, int photoCount, Options? options = null, double? musicLengthSec = null) =>
        Fit(track, photoCount, _ => 1, options, musicLengthSec);

    /// <summary>
    /// 按位置排：第 i 张占 <paramref name="slots"/>[i] 个位置（照片 1，视频片段 1 或 2）。位置不够时只放前面放得下的几张。
    /// </summary>
    public static ShowTimeline Fit(MusicTrack? track, IReadOnlyList<int> slots, Options? options = null, double? musicLengthSec = null) =>
        Fit(track, slots.Count, i => slots[i], options, musicLengthSec);

    private static ShowTimeline Fit(MusicTrack? track, int photoCount, Func<int, int> slotsOf, Options? options, double? musicLengthSec)
    {
        var o = options ?? new Options();
        if (photoCount <= 0) return new ShowTimeline(0, [], 0, 0);
        if (!HasReliableBeat(track, o)) return FitFixed(photoCount, slotsOf, o, musicLengthSec ?? track?.DurationSec);

        // before[i] = 第 i 张前面一共几个位置；只算到放得下为止
        var before = Before(photoCount, slotsOf, RawMaxPhotos(track, o));
        int n = before.Count - 1;
        double slide = BeatsPerSlide(track, o) * track.BeatSec;
        double title = TitleSec(track, o);
        double phrase = o.BarsPerPhrase * track.BarSec;
        double limit = Math.Min(o.MaxTotalSec, track.DurationSec);
        // 结束点：照片放完以后的下一个乐句边界（最后一张多停一会儿）。超过上限时少放几张，
        // 实在放不进一个乐句（曲子很短）才不对齐，照片放完再停一张的时间
        // 有结尾卡时：照片放完后结尾卡至少停 EndCardSec，再到下一个乐句边界
        double PhraseEnd(int count) =>
            track.FirstBeatSec + Math.Ceiling((title + before[count] * slide + o.EndCardSec - track.FirstBeatSec - 1e-6) / phrase) * phrase;
        while (n > 1 && PhraseEnd(n) > limit + 1e-9) n--;
        double end = PhraseEnd(n);
        if (end > limit + 1e-9) end = Math.Min(title + before[n] * slide + Math.Max(slide, o.EndCardSec), track.DurationSec);

        var starts = new double[n];
        for (int i = 0; i < n; i++) starts[i] = title + before[i] * slide;
        return Card(new ShowTimeline(title, starts, end, Math.Min(o.FadeOutSec, end - starts[^1])), title + before[n] * slide, o);
    }

    /// <summary>标题卡：从开头放到第一拍以后、至少 <see cref="Options.TitleMinSec"/> 秒的那个小节线。</summary>
    private static double TitleSec(MusicTrack track, Options o)
    {
        double t = track.FirstBeatSec;
        while (t < o.TitleMinSec) t += track.BarSec;
        return t;
    }

    private static ShowTimeline FitFixed(int photoCount, Func<int, int> slotsOf, Options o, double? musicLengthSec)
    {
        double limit = Math.Min(o.MaxTotalSec, (musicLengthSec ?? double.MaxValue) - o.FadeOutSec);
        var before = Before(photoCount, slotsOf, (int)Math.Floor((limit - o.TitleMinSec - o.EndCardSec) / o.FallbackSlideSec));
        int n = before.Count - 1;
        var starts = Enumerable.Range(0, n).Select(i => o.TitleMinSec + before[i] * o.FallbackSlideSec).ToArray();
        double photosEnd = o.TitleMinSec + before[n] * o.FallbackSlideSec;
        return Card(new ShowTimeline(o.TitleMinSec, starts, photosEnd + o.EndCardSec, o.FadeOutSec), photosEnd, o);
    }

    /// <summary>有结尾卡时标上它从哪开始（最后一张放到这里）。</summary>
    private static ShowTimeline Card(ShowTimeline t, double photosEnd, Options o) =>
        o.EndCardSec > 0 && t.PhotoCount > 0 ? t with { EndCardSec = photosEnd } : t;

    /// <summary>
    /// 前缀和：[0] = 0，[i] = 前 i 张一共几个位置；只加到不超过 <paramref name="maxSlots"/> 的那张为止（至少 1 张）。
    /// 照片数可能是 int.MaxValue（「最多几张」），所以边算边停。
    /// </summary>
    private static List<int> Before(int count, Func<int, int> slotsOf, int maxSlots)
    {
        var before = new List<int> { 0 };
        while (before.Count - 1 < count)
        {
            int next = before[^1] + Math.Max(1, slotsOf(before.Count - 1));
            if (next > maxSlots && before.Count > 1) break;
            before.Add(next);
        }
        return before;
    }
}
