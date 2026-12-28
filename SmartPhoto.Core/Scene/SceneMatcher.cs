using System.Numerics;

namespace SmartPhoto.Core.Scene;

/// <summary>
/// 全部照片的特征（常驻内存，8,700 张约 18 MB float32）和按内容匹配的规则（式样书第 5 节、第 13 节第 0 步）：
///   · 余弦的绝对值分不开好坏（不同的词整体高低不一样），用这个词在全部照片里的标准分 z = (分数 − 平均) / 标准差，
///     z ≥ <see cref="MinZ"/> 才算匹配。「东西」「照片」这类什么都像一点的词，z 很少到 3，自然几乎不匹配。
///   · 照片太少（&lt; <see cref="MinPhotosForZ"/>）时标准分不稳（一半是海边的小图库里，海边的标准分到不了 3），两个条件满足一个就算：
///     余弦 ≥ <see cref="SmallLibraryMinCosine"/>；或者余弦 ≥ <see cref="SmallLibraryLowCosine"/> 且标准分 ≥ <see cref="SmallLibraryMinZ"/>。
///   · 别的动物（第 4 步）：搜「犬」时猫的照片也常到 z 3–4。给了 <see cref="SceneRivals"/> 的特征时，一张照片对某种别的动物的
///     标准分比对这个词高出 <see cref="SceneRivals.Margin"/> 以上，就不算匹配。和这个词意思很近的（「犬」和「狗」）不比。
/// 建好以后只读，可以多线程同时查。
/// </summary>
public sealed class SceneMatcher
{
    public const double MinZ = 3.0;
    public const int MinPhotosForZ = 200;
    /// <summary>
    /// 小图库的门槛（2026-12-28 重新量的）。原来只看余弦 ≥ 0.24：84 张的示例图库里 40 个词只有 9 个搜得到，
    /// 「cat」「beach」这些英文词一张都没有（相关的照片在 0.18–0.23）。现在 40 个词搜得到 37 个，搜到的 98% 是对的。
    /// </summary>
    public const double SmallLibraryMinCosine = 0.22;
    public const double SmallLibraryLowCosine = 0.18;
    public const double SmallLibraryMinZ = 2.0;

    private readonly long[] _ids;
    private readonly float[] _vectors;   // _ids.Length × Dimensions，行优先
    private readonly int _dim;

    public int Count => _ids.Length;

    private readonly IReadOnlyList<float[]> _rivals;
    private double[][]? _rivalZ;   // 每种别的动物：每张照片的标准分（第一次要用时算）

    /// <param name="rivals">别的动物的文字特征（<see cref="SceneRivals.Words"/> 编码以后）；空时不比。</param>
    public SceneMatcher(IReadOnlyList<(long PhotoId, float[] Vector)> items, int dimensions = SceneModels.Dimensions,
        IReadOnlyList<float[]>? rivals = null)
    {
        _dim = dimensions;
        _rivals = rivals ?? [];
        _ids = new long[items.Count];
        _vectors = new float[items.Count * dimensions];
        for (int i = 0; i < items.Count; i++)
        {
            if (items[i].Vector.Length != dimensions) throw new ArgumentException($"特征的维数不是 {dimensions}。", nameof(items));
            _ids[i] = items[i].PhotoId;
            items[i].Vector.CopyTo(_vectors, i * dimensions);
        }
    }

    /// <summary>每张照片和这个词的余弦（顺序同构造时）。</summary>
    public double[] Scores(ReadOnlySpan<float> query)
    {
        if (query.Length != _dim) throw new ArgumentException($"特征的维数不是 {_dim}。", nameof(query));
        var scores = new double[_ids.Length];
        var vs = _vectors.AsSpan();
        for (int i = 0; i < _ids.Length; i++) scores[i] = Dot(vs.Slice(i * _dim, _dim), query);
        return scores;
    }

    /// <summary>按第 5 节的规则匹配到的照片 id（再去掉明显更像别的动物的）。</summary>
    public IReadOnlySet<long> Match(ReadOnlySpan<float> query)
    {
        var scores = Scores(query);
        var picked = Select(scores).ToList();
        var result = new HashSet<long>();
        if (picked.Count == 0) return result;
        if (_rivals.Count > 0 && _ids.Length >= MinPhotosForZ && ZScores(scores) is { } zq)
        {
            var rivalZ = RivalZ();
            var active = new List<double[]>();
            for (int r = 0; r < _rivals.Count; r++)
                if (Dot(_rivals[r], query) < SceneRivals.SynonymCosine) active.Add(rivalZ[r]);
            picked.RemoveAll(i => active.Exists(z => z[i] - zq[i] > SceneRivals.Margin));
        }
        foreach (int i in picked) result.Add(_ids[i]);
        return result;
    }

    /// <summary>短语里每个实词的标准分至少要这么高（<see cref="MatchPhrase"/>）。</summary>
    public const double PhraseWordMinZ = 1.0;

    /// <summary>
    /// 整句匹配（「sunset at the beach」）：整句按 <see cref="Match"/> 的规则匹配，再要求每个实词都沾边。
    /// 2026-12-28 在约 8,900 张的图库上量过：真的短语几乎不少（116 → 111、122 → 119），
    /// 几个不相干的词放在一起时去掉大部分只像其中一个的（「cat beach」139 → 19、「car flower」37 → 4）。
    /// </summary>
    public IReadOnlySet<long> MatchPhrase(ReadOnlySpan<float> phrase, IReadOnlyList<float[]> words)
    {
        var matched = Match(phrase);
        if (matched.Count == 0 || words.Count == 0) return matched;
        var result = new HashSet<long>(matched);
        foreach (var word in words)
        {
            if (ZScores(Scores(word)) is not { } z) continue;
            for (int i = 0; i < _ids.Length; i++) if (z[i] < PhraseWordMinZ) result.Remove(_ids[i]);
        }
        return result;
    }

    /// <summary>
    /// 男 / 女（<see cref="SceneGender"/>）：在有人脸的照片里，每对词（「男人」和「女人」……）哪个更像，
    /// 差除以这对词在这些照片里的标准差再平均；男的一边 &gt; <see cref="SceneGender.MinGap"/> 算男，女的一边同样。
    /// 有人脸的照片太少（&lt; <see cref="SceneGender.MinFacePhotos"/>）时标准差不稳，返回空。
    /// </summary>
    /// <param name="pairs">每对词的文字特征（男、女）。</param>
    /// <param name="facePhotos">有人脸的照片 id。</param>
    public IReadOnlySet<long> MatchGender(bool male, IReadOnlyList<(float[] Male, float[] Female)> pairs, IReadOnlySet<long> facePhotos)
    {
        var result = new HashSet<long>();
        var idx = new List<int>();
        for (int i = 0; i < _ids.Length; i++) if (facePhotos.Contains(_ids[i])) idx.Add(i);
        if (pairs.Count == 0 || idx.Count < SceneGender.MinFacePhotos) return result;
        var g = new double[idx.Count];
        var vs = _vectors.AsSpan();
        var diff = new double[idx.Count];
        foreach (var (m, f) in pairs)
        {
            double sum = 0, sq = 0;
            for (int k = 0; k < idx.Count; k++)
            {
                var v = vs.Slice(idx[k] * _dim, _dim);
                diff[k] = Dot(v, m) - Dot(v, f);
                sum += diff[k];
            }
            double mean = sum / idx.Count;
            foreach (var d in diff) sq += (d - mean) * (d - mean);
            double sd = Math.Sqrt(sq / idx.Count);
            if (sd < 1e-9) continue;
            for (int k = 0; k < idx.Count; k++) g[k] += diff[k] / sd / pairs.Count;
        }
        for (int k = 0; k < idx.Count; k++)
            if ((male ? g[k] : -g[k]) > SceneGender.MinGap) result.Add(_ids[idx[k]]);
        return result;
    }

    private double[][] RivalZ()
    {
        if (Volatile.Read(ref _rivalZ) is { } done) return done;
        var all = new double[_rivals.Count][];
        for (int r = 0; r < _rivals.Count; r++) all[r] = ZScores(Scores(_rivals[r])) ?? new double[_ids.Length];
        Volatile.Write(ref _rivalZ, all);
        return all;
    }

    /// <summary>标准分；全一样时 null。</summary>
    private static double[]? ZScores(IReadOnlyList<double> scores)
    {
        double mean = 0;
        foreach (var x in scores) mean += x;
        mean /= scores.Count;
        double var = 0;
        foreach (var x in scores) var += (x - mean) * (x - mean);
        double sd = Math.Sqrt(var / scores.Count);
        if (sd < 1e-9) return null;
        var z = new double[scores.Count];
        for (int i = 0; i < z.Length; i++) z[i] = (scores[i] - mean) / sd;
        return z;
    }

    /// <summary>规则本身（给测试和 <see cref="Match"/> 用）：返回匹配的下标。</summary>
    public static IEnumerable<int> Select(IReadOnlyList<double> scores)
    {
        int n = scores.Count;
        if (n == 0) yield break;
        if (n < MinPhotosForZ)
        {
            var z = ZScores(scores);
            for (int i = 0; i < n; i++)
                if (scores[i] >= SmallLibraryMinCosine || (z is not null && scores[i] >= SmallLibraryLowCosine && z[i] >= SmallLibraryMinZ))
                    yield return i;
            yield break;
        }
        double mean = 0;
        for (int i = 0; i < n; i++) mean += scores[i];
        mean /= n;
        double var = 0;
        for (int i = 0; i < n; i++) var += (scores[i] - mean) * (scores[i] - mean);
        double sd = Math.Sqrt(var / n);
        if (sd < 1e-9) yield break;   // 全一样：说明不了什么
        double cut = mean + MinZ * sd;
        for (int i = 0; i < n; i++) if (scores[i] >= cut) yield return i;
    }

    private static float Dot(ReadOnlySpan<float> a, ReadOnlySpan<float> b)
    {
        float s = 0;
        int i = 0;
        if (Vector.IsHardwareAccelerated)
        {
            var acc = Vector<float>.Zero;
            for (; i <= a.Length - Vector<float>.Count; i += Vector<float>.Count)
                acc += new Vector<float>(a[i..]) * new Vector<float>(b[i..]);
            s = Vector.Dot(acc, Vector<float>.One);
        }
        for (; i < a.Length; i++) s += a[i] * b[i];
        return s;
    }
}

/// <summary>
/// 去掉「明显更像别的动物」的匹配（式样书第 13 节第 4 步）：在自己的图库上量过，搜「犬」的 42 张里有 8 张猫，
/// 这样比一下剩 35 张、4 张猫；「puppy」90 → 65 张（猫 28 → 12）；「猫」「cat」一张猫都不少，不是动物的词几乎不变。
/// 只比动物：「风景」「插画」「道路」这类宽的词也拿来比时，「风景」「卡通」「马路」自己的结果会被挤掉。
/// </summary>
public static class SceneRivals
{
    public static readonly IReadOnlyList<string> Words =
        ["猫", "狗", "鸟", "鱼", "马", "牛", "兔子", "仓鼠", "熊", "狮子", "老虎", "猴子", "羊", "猪", "鸭子"];

    /// <summary>别的动物的标准分比这个词高出多少才去掉。</summary>
    public const double Margin = 0.5;

    /// <summary>
    /// 文字特征的余弦 ≥ 这个值算意思很近、不比（量过：犬–狗 0.94、cat–猫 0.89、ねこ–猫 0.93；不同的东西最高是犬–猫 0.86）。
    /// </summary>
    public const double SynonymCosine = 0.875;
}

/// <summary>
/// 搜「男人」「女士」「male」这类词（式样书第 13 节第 4 步）：人脸的照片在图库里太多，标准分很少到 3（「男人」只有 14 张），
/// 改成在有人脸（能分组的）照片里比「男」和「女」哪个更像。自己的图库上量过：差 ≥ 0.5 时男 346 张、女 566 张，
/// 认得出是谁的单人照片里 96% 分对（189 对、7 错，错的都是同一个人），另有 11% 两边都不算。
/// 「男孩」「女孩」不走这条（会把大人也算进来），照旧。
/// </summary>
public static class SceneGender
{
    /// <summary>拿来比的几对词（中文、英文各两对，平均起来哪个词搜都一样）。</summary>
    public static readonly IReadOnlyList<(string Male, string Female)> Pairs =
        [("男人", "女人"), ("男士", "女士"), ("male", "female"), ("man", "woman")];

    /// <summary>平均以后的差（以标准差计）超过多少才算。</summary>
    public const double MinGap = 0.5;

    /// <summary>有人脸的照片少于这么多张时不比。</summary>
    public const int MinFacePhotos = 20;

    private static readonly HashSet<string> MaleWords = new(StringComparer.OrdinalIgnoreCase)
        { "男", "男人", "男士", "男性", "男子", "男の人", "man", "men", "male", "males" };
    private static readonly HashSet<string> FemaleWords = new(StringComparer.OrdinalIgnoreCase)
        { "女", "女人", "女士", "女性", "女子", "女の人", "woman", "women", "female", "females" };

    /// <summary>搜索词是男（true）、女（false），还是都不是（null）。</summary>
    public static bool? Of(string term)
    {
        var t = term.Trim();
        return MaleWords.Contains(t) ? true : FemaleWords.Contains(t) ? false : null;
    }
}
