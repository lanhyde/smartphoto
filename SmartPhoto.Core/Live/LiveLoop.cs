namespace SmartPhoto.Core.Live;

/// <summary>输出的一帧：<see cref="A"/> 和 <see cref="B"/> 两帧按 <see cref="Weight"/> 混（0 = 只有 A；B = A 时就是这一帧）。</summary>
public readonly record struct BlendFrame(int A, int B, double Weight)
{
    public static BlendFrame Plain(int i) => new(i, i, 0);
}

/// <summary>找到的循环：从第 <see cref="Start"/> 帧到第 <see cref="End"/> 帧；<see cref="Seam"/> = 首尾两帧的差 / 平常相邻两帧的差。</summary>
public sealed record LiveLoopChoice(int Start, int End, double Seam)
{
    /// <summary>首尾差得太多（人走出了画面）：编辑器里写「这张首尾接不太上」。</summary>
    public bool PoorSeam => Seam > LiveLoop.PoorSeam;
}

/// <summary>
/// 循环（docs/design/live-effects.md 第 5 节）：对齐后的帧里找首尾差不多像、又尽量长的一段，最后 0.3 秒和开头交叉淡化。
/// 第 0 步：只挑最像的那一对时几乎都只有最短的那么长，所以在「差不多像」的里挑最长的。
/// </summary>
public static class LiveLoop
{
    public const double MinSec = 1.2;
    public const double CrossfadeSec = 0.3;
    /// <summary>首尾的差不超过最像那一对的这么多倍 + <see cref="SimilarSlack"/> 都算「差不多像」。</summary>
    public const double SimilarRatio = 1.25;
    public const double SimilarSlack = 0.3;
    /// <summary>
    /// 首尾的差超过平常相邻两帧的这么多倍算「接不太上」。第 0 步的 20 张（你看过，都可以）是 1.8–12.3：交叉淡化以后看不出来，
    /// 所以门槛放在它们上面（第 2 步量的，docs/design/live-effects.md 第 15 节）；第 4 步你试的时候再看。
    /// </summary>
    public const double PoorSeam = 15.0;

    /// <summary>
    /// 在对齐、缩小后的帧里找循环；<paramref name="margin"/> 是对齐要裁的边（比较时不看边上）。帧太少（不到 <see cref="LiveEffectRules.MinFrames"/>）返回 null。
    /// </summary>
    public static LiveLoopChoice? Find(IReadOnlyList<GrayFrame> aligned, double fps, double margin = 0)
    {
        int n = aligned.Count;
        if (n < LiveEffectRules.MinFrames || fps <= 0) return null;
        int minLen = Math.Min(Math.Max((int)Math.Round(fps * MinSec), 6), n - 1);
        var adjacent = new double[n - 1];
        for (int k = 0; k < n - 1; k++) adjacent[k] = GrayFrame.MeanAbsDiff(aligned[k], aligned[k + 1], margin);
        Array.Sort(adjacent);
        double typical = Math.Max(adjacent[adjacent.Length / 2], 1e-3);

        var pairs = new List<(double Seam, int I, int J)>();
        for (int i = 0; i < n; i++)
            for (int j = i + minLen; j < n; j++)
                pairs.Add((GrayFrame.MeanAbsDiff(aligned[i], aligned[j], margin) / typical, i, j));
        double best = pairs.Min(p => p.Seam);
        var pick = pairs.Where(p => p.Seam <= best * SimilarRatio + SimilarSlack)
            .OrderByDescending(p => p.J - p.I).ThenBy(p => p.Seam).ThenBy(p => p.I).First();
        return new LiveLoopChoice(pick.I, pick.J, pick.Seam);
    }

    /// <summary>
    /// 循环一遍要放的帧：从 start 放到 end，最后 K 帧（0.3 秒）慢慢混成开头前的 K 帧，接到开头时看不出来。
    /// 放完接着从第一项再放。K 不超过这一段的三分之一。
    /// </summary>
    public static IReadOnlyList<BlendFrame> Frames(int start, int end, double fps)
    {
        if (end <= start) throw new ArgumentException(L("循环至少需要两帧"));
        int n = end - start + 1;
        int k = Math.Min(Math.Max(2, (int)Math.Round(CrossfadeSec * fps)), (n - 1) / 3);
        var result = new List<BlendFrame>(n - k);
        for (int t = k; t < n; t++)
        {
            if (t >= n - k)
            {
                double a = (t - (n - k) + 1) / (double)(k + 1);
                result.Add(new BlendFrame(start + t, start + t - (n - k), a));
            }
            else result.Add(BlendFrame.Plain(start + t));
        }
        return result;
    }
}

/// <summary>来回（第 6 节）：正着放到最后，再倒着放回第一帧（首尾两帧不重复），接着再来。</summary>
public static class LiveBounce
{
    public static IReadOnlyList<int> Frames(int count)
    {
        if (count <= 0) return [];
        if (count == 1) return [0];
        var r = new List<int>(2 * count - 2);
        for (int i = 0; i < count; i++) r.Add(i);
        for (int i = count - 2; i >= 1; i--) r.Add(i);
        return r;
    }
}

/// <summary>哪些效果能用（第 11 节）：视频太短、帧太少时只能实况和来回。</summary>
public static class LiveEffectRules
{
    public const double MinSec = 1.0;
    public const int MinFrames = 10;

    public static bool LongEnough(double durationSec, int frames) => durationSec >= MinSec && frames >= MinFrames;

    public static bool IsAvailable(Editing.LiveEffect effect, double durationSec, int frames) =>
        effect is Editing.LiveEffect.Live or Editing.LiveEffect.Bounce ? frames >= 2 : LongEnough(durationSec, frames);
}
