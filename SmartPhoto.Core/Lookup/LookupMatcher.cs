using SmartPhoto.Core.Memories;

namespace SmartPhoto.Core.Lookup;

/// <summary>把握分三档（第 10 节第 7 条）。存进数据库的值，不能改。</summary>
public enum LookupTier { None = 0, Maybe = 1, Strong = 2 }

/// <summary>为什么没认出来（界面上的说法用）。</summary>
public enum LookupMiss
{
    None,
    /// <summary>不是要认的东西（人、风景、文件……），或者哪一类都不够像。</summary>
    NoCategory,
    /// <summary>有位置，但附近 3 公里内没有名字表里的地标。</summary>
    NoNearbyLandmark,
    /// <summary>那一类里没有够像的名字。</summary>
    TooWeak,
    /// <summary>拍文件的照片不认（第 9 节）。</summary>
    Document,
}

/// <summary>一个候选：<see cref="Probability"/> 是这一类候选里的占比（softmax），<see cref="Similarity"/> 是原始相似度。</summary>
public sealed record LookupCandidate(LabelEntry Label, float Probability, float Similarity);

/// <summary>照片上的一块（相对坐标 0–1）。</summary>
public readonly record struct LookupRegion(float X, float Y, float Width, float Height);

/// <summary>认一张照片的结果。<see cref="Candidates"/> 按把握从高到低，最多 3 个；没认出来时可能还有（低于线的，调试用）。</summary>
public sealed record LookupResult(
    LookupTier Tier, LookupMiss Miss, LookupCategory? Category, float CategoryProbability,
    IReadOnlyList<LookupCandidate> Candidates, bool FromCrop)
{
    public LookupCandidate? Best => Tier == LookupTier.None || Candidates.Count == 0 ? null : Candidates[0];

    /// <summary>用了裁框时，裁的那块在照片上的位置（相对坐标 0–1，转正后的照片）；大图里框出来。</summary>
    public LookupRegion? CropRegion { get; init; }

    public static LookupResult NotFound(LookupMiss miss, LookupCategory? category = null, float categoryProbability = 0) =>
        new(LookupTier.None, miss, category, categoryProbability, [], false);
}

/// <summary>
/// 视觉查询的「认」（docs/design/visual-lookup.md 第 3 节，线是第 13 节第 0 步在图库上定的）：
/// 先认大类（softmax，要认的那类 ≥ 0.5），再在那一类的名字里挑（softmax 占比 + 原始相似度下限）；
/// 地标有位置时只在 3 公里内挑；各类按第 0 步的准确度限制最高说到哪一档。
/// 全部是比特征，没有模型，线程安全。
/// </summary>
public sealed class LookupMatcher
{
    /// <summary>规则的版本：线、各类的限制改了就加一（和 <see cref="LabelTable.Version"/> 一起记在标签里，变了重认）。</summary>
    public const int RulesVersion = 2;

    public const float LogitScale = 100f;
    public const float CategoryThreshold = 0.5f;
    public const float StrongThreshold = 0.6f;
    public const float MaybeThreshold = 0.3f;
    /// <summary>花色只在花色之间比时，第一名要占到多少才说「可能是」（第 15 节：图库 137 张猫，约 95% 对）。</summary>
    public const float CoatThreshold = 0.5f;
    public const float MinSimilarity = 0.20f;
    public const float MinLandmarkSimilarity = 0.24f;
    public const double LandmarkRadiusKm = 3.0;
    public const int MaxCandidates = 3;

    private readonly LabelTable _table;

    public LookupMatcher(LabelTable table) => _table = table;

    public LabelTable Table => _table;

    /// <summary>标签记的版本：表和规则任何一个变了都要重认。</summary>
    public int TagVersion => _table.Version * 1000 + RulesVersion;

    /// <summary>裁框重认对哪几类有用（第 13 节第 0 步：小的动物、鸟、花）。</summary>
    public static bool UsesCrop(LookupCategory c) =>
        c is LookupCategory.Dog or LookupCategory.Cat or LookupCategory.Bird or LookupCategory.Animal or LookupCategory.Plant;

    /// <summary>
    /// 最高说到哪一档（第 13 节第 0 步、第 1 步）：美食、植物、没有位置的地标最多「可能是」（准确度到不了九成）；
    /// 猫狗的品种只说「很像」（混种多，「可能是」几乎都错），花色和「田园犬」这种手写的叫法（编号 x- 开头）照常两档。
    /// </summary>
    public static (bool AllowStrong, bool AllowMaybe) Policy(LabelEntry label, bool hasLocation) => label.Category switch
    {
        LookupCategory.Food or LookupCategory.Plant => (false, true),
        LookupCategory.Landmark when !hasLocation => (false, true),
        LookupCategory.Dog or LookupCategory.Cat when !IsGeneralName(label) => (true, false),
        _ => (true, true),
    };

    /// <summary>手写的通用叫法（花色、田园犬）：不是品种。</summary>
    public static bool IsGeneralName(LabelEntry label) => label.Id.StartsWith("x-", StringComparison.Ordinal);

    /// <summary>
    /// 认一张照片。<paramref name="image"/> 是整张的场景特征（单位长度）；<paramref name="crop"/> 是主体框裁出来的特征（没有为 null，
    /// 只有 <see cref="UsesCrop"/> 的类才用）；<paramref name="excluded"/> 是这张照片上点过「不是这个」的名字。
    /// </summary>
    public LookupResult Match(ReadOnlySpan<float> image, ReadOnlySpan<float> crop = default, GeoPoint? location = null,
        IReadOnlySet<string>? excluded = null, bool isDocument = false)
    {
        if (isDocument) return LookupResult.NotFound(LookupMiss.Document);
        var (category, catProb) = PickCategory(image);
        if (category is null) return LookupResult.NotFound(LookupMiss.NoCategory, null, catProb);
        var c = category.Value;

        var candidates = Candidates(c, location, excluded);
        if (candidates.Count == 0)
            return LookupResult.NotFound(c == LookupCategory.Landmark && location is not null ? LookupMiss.NoNearbyLandmark : LookupMiss.TooWeak, c, catProb);

        float floor = c == LookupCategory.Landmark ? MinLandmarkSimilarity : MinSimilarity;
        var whole = Rank(image, candidates);
        bool fromCrop = false;
        if (!crop.IsEmpty && UsesCrop(c))
        {
            // 取更有把握的：先看够不够下限，再看占比，再看相似度（只有一个候选时占比都是 1）
            var cropped = Rank(crop, candidates);
            static (bool, float, float) Key(LookupCandidate x, float floor) => (x.Similarity >= floor, x.Probability, x.Similarity);
            if (Key(cropped[0], floor).CompareTo(Key(whole[0], floor)) > 0) (whole, fromCrop) = (cropped, true);
        }

        var best = whole[0];
        c = best.Label.Category;
        var (allowStrong, allowMaybe) = Policy(best.Label, location is not null);
        var tier = best.Similarity < floor ? LookupTier.None
            : best.Probability >= StrongThreshold ? LookupTier.Strong
            : best.Probability >= MaybeThreshold ? LookupTier.Maybe
            : LookupTier.None;
        if (tier == LookupTier.Strong && !allowStrong) tier = LookupTier.Maybe;
        if (tier == LookupTier.Maybe && !allowMaybe) tier = LookupTier.None;
        if (tier == LookupTier.None && CoatOnly(c, candidates, image, crop, floor) is { } coat)
            return new LookupResult(LookupTier.Maybe, LookupMiss.None, c, catProb, coat.Ranked, coat.FromCrop);
        return new LookupResult(tier, tier == LookupTier.None ? LookupMiss.TooWeak : LookupMiss.None, c, catProb, whole, fromCrop);
    }

    /// <summary>
    /// 猫狗的品种名很多，和花色一起比时花色的占比被摊薄（家里的奶牛猫多数只有 0.1–0.3，第 15 节）。
    /// 全部名字一起比没认出来时，只在花色这些通用叫法（至少两个）之间再比一次，第一名占到 <see cref="CoatThreshold"/> 而且够像就说「可能是」。
    /// 整张和裁框都比，取更有把握的。
    /// </summary>
    private static (List<LookupCandidate> Ranked, bool FromCrop)? CoatOnly(LookupCategory c, IReadOnlyList<LabelEntry> candidates,
        ReadOnlySpan<float> image, ReadOnlySpan<float> crop, float floor)
    {
        if (c is not (LookupCategory.Cat or LookupCategory.Dog)) return null;
        var coats = candidates.Where(l => l.Category == c && IsGeneralName(l)).ToList();
        if (coats.Count < 2) return null;
        var whole = Rank(image, coats);
        bool fromCrop = false;
        if (!crop.IsEmpty)
        {
            var cropped = Rank(crop, coats);
            if ((cropped[0].Similarity >= floor, cropped[0].Probability).CompareTo((whole[0].Similarity >= floor, whole[0].Probability)) > 0)
                (whole, fromCrop) = (cropped, true);
        }
        return whole[0].Similarity >= floor && whole[0].Probability >= CoatThreshold ? (whole, fromCrop) : null;
    }

    /// <summary>大类：全部说法一起 softmax，同一类的加起来；要认的类里最大的那个 ≥ 0.5 才算，否则 null。</summary>
    public (LookupCategory? Category, float Probability) PickCategory(ReadOnlySpan<float> image)
    {
        var cats = _table.Categories;
        if (cats.Count == 0) return (null, 0);
        var logits = new float[cats.Count];
        for (int i = 0; i < cats.Count; i++) logits[i] = LogitScale * Dot(image, cats[i].Vector);
        var p = Softmax(logits);
        var sums = new Dictionary<LookupCategory, float>();
        for (int i = 0; i < cats.Count; i++)
            if (cats[i].Category is { } c) sums[c] = sums.GetValueOrDefault(c) + p[i];
        if (sums.Count == 0) return (null, 0);
        var best = sums.MaxBy(kv => kv.Value);
        return best.Value >= CategoryThreshold ? (best.Key, best.Value) : (null, best.Value);
    }

    /// <summary>这一类要比的名字：去掉「不是这个」的；地标有位置时只要 3 公里内的。</summary>
    public IReadOnlyList<LabelEntry> Candidates(LookupCategory c, GeoPoint? location, IReadOnlySet<string>? excluded = null)
    {
        // 「动物园里的动物」这句也很像动物园里的鸟（鸵鸟、火烈鸟）：认成动物时鸟的名字一起比，结果按名字的类别算（第 1 步试过）
        IEnumerable<LabelEntry> all = c == LookupCategory.Animal ? _table.InCategory(c).Concat(_table.InCategory(LookupCategory.Bird)) : _table.InCategory(c);
        if (excluded is { Count: > 0 }) all = all.Where(l => !excluded.Contains(l.Id));
        if (c == LookupCategory.Landmark && location is { } at)
            all = all.Where(l => l.HasLocation && at.KmTo(new GeoPoint(l.Latitude!.Value, l.Longitude!.Value)) <= LandmarkRadiusKm);
        return all.ToList();
    }

    /// <summary>名字之间 softmax，按占比从高到低取前 <see cref="MaxCandidates"/> 个。</summary>
    private static List<LookupCandidate> Rank(ReadOnlySpan<float> v, IReadOnlyList<LabelEntry> labels)
    {
        var sims = new float[labels.Count];
        var logits = new float[labels.Count];
        for (int i = 0; i < labels.Count; i++)
        {
            sims[i] = Dot(v, labels[i].Vector);
            logits[i] = LogitScale * sims[i];
        }
        var p = Softmax(logits);
        return Enumerable.Range(0, labels.Count).OrderByDescending(i => p[i]).Take(MaxCandidates)
            .Select(i => new LookupCandidate(labels[i], p[i], sims[i])).ToList();
    }

    private static float Dot(ReadOnlySpan<float> a, ReadOnlySpan<float> b)
    {
        int n = Math.Min(a.Length, b.Length);
        float s = 0;
        for (int i = 0; i < n; i++) s += a[i] * b[i];
        return s;
    }

    private static float[] Softmax(float[] logits)
    {
        float max = logits.Max();
        var p = new float[logits.Length];
        double sum = 0;
        for (int i = 0; i < p.Length; i++) sum += p[i] = MathF.Exp(logits[i] - max);
        for (int i = 0; i < p.Length; i++) p[i] = (float)(p[i] / sum);
        return p;
    }

}
