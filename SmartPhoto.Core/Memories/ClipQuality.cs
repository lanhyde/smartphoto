namespace SmartPhoto.Core.Memories;

/// <summary>视频里一秒的画面能不能用（docs/design/clip-quality.md 第 2 节）。存进数据库的值，不能改。</summary>
public enum ClipSecond : byte
{
    Ok = 0,
    /// <summary>几乎全黑。</summary>
    Dark = 1,
    /// <summary>误拍：脚、地面、裤腿、包里、手指挡住（场景搜索的模型认的）。</summary>
    Misshot = 2,
}

/// <summary>
/// 回忆片段挑掉误拍和太暗的（docs/design/clip-quality.md）：每秒一帧判断能不能用，整段大部分不能用的不当片段，
/// 剪的那几秒避开不能用的。都是纯计算；取帧、跑模型在后台分析里。
/// 每秒的标记：第 i 个字节管视频的 [i, i+1) 秒。
/// </summary>
public static class ClipQuality
{
    /// <summary>判断规则的版本：规则或词改了就加 1，已经看过的视频重新看。</summary>
    public const int Version = 1;

    /// <summary>几乎全黑：平均亮度低于这个（0–255）……</summary>
    public const double DarkMean = 10;

    /// <summary>……而且最亮的 5% 也低于这个（夜景、烟花这种有亮点的不算）。</summary>
    public const double DarkP95 = 40;

    /// <summary>误拍那些词的概率加起来超过这个，这一秒算误拍。</summary>
    public const double MisshotThreshold = 0.5;

    /// <summary>模型的打分乘这个再做 softmax（CLIP 的 logit scale）。</summary>
    public const double LogitScale = 100;

    /// <summary>超过这么多的秒不能用，整段视频不当片段（海边光脚踩浪那段 53%，是故意拍的）。</summary>
    public const double MaxBadShare = 0.8;

    /// <summary>一段视频最多取几帧（长视频加大间隔）。</summary>
    public const int MaxFrames = 120;

    /// <summary>长视频在 1/3 处前后这么多秒里照样每秒取一帧：片段在那附近剪，几秒的误拍不能漏（第 2 步：386 秒的视频每 3.2 秒一帧，漏了玻璃栈道上的脚）。</summary>
    public const double DenseAroundSec = 30;

    /// <summary>
    /// 误拍的词（第 0 步定的，第 2 步去掉了中文的「脚」「地面」「裤子」：在图库里认错了街上的人群、穿裤子的小孩、动物园里的老虎，第 11 节）。
    /// </summary>
    public static readonly IReadOnlyList<string> MisshotPrompts =
    [
        "feet", "shoes", "the floor", "the ground", "a close-up of jeans", "a close-up of a leg", "pants",
        "the inside of a bag", "a finger covering the lens",
    ];

    /// <summary>普通内容的词：和误拍的词一起做 softmax，好的画面的概率落在这些上面。</summary>
    public static readonly IReadOnlyList<string> NormalPrompts =
    [
        "a landscape", "mountains", "the sky", "clouds", "a city at night", "night view", "people", "a woman", "a child",
        "a baby", "a cat", "a dog", "a bird", "flowers", "cherry blossoms", "a building", "the sea", "water", "a fish tank",
        "food", "an airplane wing", "a sunset", "a street", "a park", "trees", "a computer screen", "a blurry photo", "a dark photo",
        // 第 2 步加的：池塘里的鱼、假山、动物、玩具、街上的人群被认成了误拍
        "fish", "a pond", "green plants", "grass", "rocks", "an animal", "a toy", "a crowd", "people walking on a street",
    ];

    /// <summary>全部的词：前面是误拍的，后面是普通的（<see cref="MisshotProbability"/> 按这个顺序收文本特征）。</summary>
    public static IReadOnlyList<string> AllPrompts => [.. MisshotPrompts, .. NormalPrompts];

    // ---------------- 一帧 ----------------

    /// <summary>几乎全黑。</summary>
    public static bool IsDark(double mean, double p95) => mean < DarkMean && p95 < DarkP95;

    /// <summary>BGRA 画面的平均亮度和 95% 分位（Rec.601 亮度，0–255）。</summary>
    public static (double Mean, double P95) Luma(ReadOnlySpan<byte> bgra, int width, int height)
    {
        int n = width * height;
        if (n <= 0 || bgra.Length < n * 4) return (0, 0);
        Span<int> hist = stackalloc int[256];
        long sum = 0;
        for (int i = 0; i < n; i++)
        {
            int o = i * 4;
            int y = (114 * bgra[o] + 587 * bgra[o + 1] + 299 * bgra[o + 2] + 500) / 1000;
            hist[y]++;
            sum += y;
        }
        int target = (int)Math.Ceiling(n * 0.95), acc = 0, p95 = 255;
        for (int v = 0; v < 256; v++)
        {
            acc += hist[v];
            if (acc >= target) { p95 = v; break; }
        }
        return ((double)sum / n, p95);
    }

    /// <summary>
    /// 误拍的概率：图像特征和全部词（<see cref="AllPrompts"/> 的顺序，单位长度）的余弦 × <see cref="LogitScale"/> 做 softmax，
    /// 前 <see cref="MisshotPrompts"/> 个加起来。
    /// </summary>
    public static double MisshotProbability(ReadOnlySpan<float> image, IReadOnlyList<float[]> prompts) =>
        PromptShare(image, prompts, MisshotPrompts.Count);

    /// <summary>
    /// 图像特征和一串词（单位长度的文本特征）的余弦 × <see cref="LogitScale"/> 做 softmax，前 <paramref name="firstCount"/> 个词加起来的概率。
    /// </summary>
    public static double PromptShare(ReadOnlySpan<float> image, IReadOnlyList<float[]> prompts, int firstCount)
    {
        if (prompts.Count == 0) return 0;
        var logits = new double[prompts.Count];
        double max = double.MinValue, norm = 0;
        for (int k = 0; k < image.Length; k++) norm += image[k] * image[k];
        norm = norm > 0 ? Math.Sqrt(norm) : 1;
        for (int p = 0; p < prompts.Count; p++)
        {
            var t = prompts[p];
            double dot = 0;
            for (int k = 0; k < image.Length && k < t.Length; k++) dot += image[k] * t[k];
            logits[p] = LogitScale * dot / norm;
            max = Math.Max(max, logits[p]);
        }
        double total = 0, first = 0;
        for (int p = 0; p < logits.Length; p++)
        {
            double e = Math.Exp(logits[p] - max);
            total += e;
            if (p < firstCount) first += e;
        }
        return first / total;
    }

    /// <summary>一帧的结论：太暗优先（全黑的画面模型的打分没有意义）；没有模型时 <paramref name="misshot"/> 传 null。</summary>
    public static ClipSecond Classify(double mean, double p95, double? misshot) =>
        IsDark(mean, p95) ? ClipSecond.Dark
        : misshot is { } m && m > MisshotThreshold ? ClipSecond.Misshot
        : ClipSecond.Ok;

    // ---------------- 一段视频 ----------------

    /// <summary>视频有几秒（标记的个数）：向上取整，至少 1。</summary>
    public static int SecondCount(double durationSec) => Math.Max(1, (int)Math.Ceiling(durationSec - 1e-6));

    /// <summary>
    /// 在第几秒取帧（从早到晚）：每秒一帧（取每一秒的中间）；超过 <see cref="MaxFrames"/> 秒的视频平均取 <see cref="MaxFrames"/> 帧，
    /// 再加上 1/3 处前后 <see cref="DenseAroundSec"/> 秒里每秒一帧。
    /// </summary>
    public static IReadOnlyList<double> SampleTimes(double durationSec)
    {
        if (durationSec <= 0) return [];
        int seconds = SecondCount(durationSec);
        double Mid(int i) => Math.Min(i + 0.5, Math.Max(0, durationSec - 0.05));
        if (seconds <= MaxFrames) return [.. Enumerable.Range(0, seconds).Select(Mid)];
        double step = durationSec / MaxFrames;
        double third = durationSec / 3;
        int from = Math.Max(0, (int)Math.Floor(third - DenseAroundSec)), to = Math.Min(seconds, (int)Math.Ceiling(third + DenseAroundSec));
        var times = Enumerable.Range(0, MaxFrames).Select(i => (i + 0.5) * step)
            .Where(t => t < from || t >= to)
            .Concat(Enumerable.Range(from, to - from).Select(Mid));
        return [.. times.Order()];
    }

    /// <summary>取到的帧（时间、结论）摊到每一秒：每一秒用离它中间最近的那一帧。没有帧时全部算能用。</summary>
    public static byte[] ToSeconds(double durationSec, IReadOnlyList<(double TimeSec, ClipSecond Value)> samples)
    {
        var result = new byte[SecondCount(durationSec)];
        if (samples.Count == 0) return result;
        var sorted = samples.OrderBy(s => s.TimeSec).ToArray();
        int j = 0;
        for (int i = 0; i < result.Length; i++)
        {
            double mid = i + 0.5;
            while (j + 1 < sorted.Length && Math.Abs(sorted[j + 1].TimeSec - mid) <= Math.Abs(sorted[j].TimeSec - mid)) j++;
            result[i] = (byte)sorted[j].Value;
        }
        return result;
    }

    /// <summary>不能用的秒占多少。</summary>
    public static double BadShare(ReadOnlySpan<byte> seconds)
    {
        if (seconds.Length == 0) return 0;
        int bad = 0;
        foreach (var s in seconds) if (s != (byte)ClipSecond.Ok) bad++;
        return (double)bad / seconds.Length;
    }

    /// <summary>整段能不能当片段：不能用的秒不超过 <see cref="MaxBadShare"/>。</summary>
    public static bool Usable(ReadOnlySpan<byte> seconds) => seconds.Length == 0 || BadShare(seconds) <= MaxBadShare + 1e-9;

    /// <summary>都能用的几段时间 [Start, End)（秒，截到视频的长度），按时间排。</summary>
    public static IReadOnlyList<(double Start, double End)> CleanRuns(double durationSec, ReadOnlySpan<byte> seconds)
    {
        var runs = new List<(double, double)>();
        int i = 0;
        while (i < seconds.Length)
        {
            if (seconds[i] != (byte)ClipSecond.Ok) { i++; continue; }
            int j = i;
            while (j < seconds.Length && seconds[j] == (byte)ClipSecond.Ok) j++;
            double end = Math.Min(j, durationSec);
            if (end > i) runs.Add((i, end));
            i = j;
        }
        return runs;
    }

    /// <summary>
    /// 挑片段时当作视频有多长：没看过（<paramref name="seconds"/> 为 null）就是时长；整段不能用为 0；
    /// 否则是最长的一段都能用的时间（这样占几个位置、够不够长都按能用的部分算，<see cref="MemoryClips.SlotsFor"/>）。
    /// </summary>
    public static double UsableDuration(double durationSec, byte[]? seconds)
    {
        if (seconds is null) return durationSec;
        if (!Usable(seconds)) return 0;
        var runs = CleanRuns(durationSec, seconds);
        return runs.Count == 0 ? 0 : runs.Max(r => r.End - r.Start);
    }

    /// <summary>
    /// 片段从第几秒开始（第 3 节）：先按原来的 1/3 规则（<see cref="MemoryClips.StartSec"/>）；没看过、或者那几秒都能用就不变。
    /// 否则在都能用的几段里找放得下 <paramref name="clipSec"/> 秒的位置，挑离原来最近的，一样近挑后面的（开头更常是误拍）；
    /// 在一段里也照样让开视频的开头、结尾 <see cref="MemoryClips.EdgeSec"/>（放不下时不让）。找不到返回 null（这段不当片段）。
    /// </summary>
    public static double? StartSec(double durationSec, double clipSec, byte[]? seconds)
    {
        double original = MemoryClips.StartSec(durationSec, clipSec);
        if (seconds is null) return original;
        if (!Usable(seconds)) return null;
        if (IsClean(original, clipSec, seconds)) return original;

        double? best = null;
        foreach (var (start, end) in CleanRuns(durationSec, seconds))
        {
            if (end - start < clipSec - 1e-9) continue;
            double lo = start, hi = end - clipSec;
            // 让开视频的开头、结尾（放得下时）
            if (start <= 0) lo = Math.Min(MemoryClips.EdgeSec, hi);
            if (end >= durationSec - 1e-9) hi = Math.Max(lo, Math.Min(hi, durationSec - MemoryClips.EdgeSec - clipSec));
            double candidate = Math.Clamp(original, lo, hi);
            if (best is not { } b || Math.Abs(candidate - original) < Math.Abs(b - original) - 1e-9
                || (Math.Abs(Math.Abs(candidate - original) - Math.Abs(b - original)) <= 1e-9 && candidate > b))
                best = candidate;
        }
        return best;
    }

    /// <summary>[start, start + length) 碰到的每一秒都能用。</summary>
    public static bool IsClean(double start, double length, ReadOnlySpan<byte> seconds)
    {
        int from = Math.Max(0, (int)Math.Floor(start + 1e-9));
        int to = Math.Min(seconds.Length, (int)Math.Ceiling(start + length - 1e-9));
        for (int i = from; i < to; i++)
            if (seconds[i] != (byte)ClipSecond.Ok) return false;
        return true;
    }
}
