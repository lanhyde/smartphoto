namespace SmartPhoto.Core.Faces;

/// <summary>参与分组的一张脸 / 一只猫狗：id 和单位长度的特征。</summary>
public sealed record ClusterFace(long Id, float[] Vector);

/// <summary>一个已有的人 / 宠物：归进它的全部能分组的脸。</summary>
public sealed record ClusterPerson(long Id, IReadOnlyList<float[]> Vectors);

/// <summary>
/// 一次分组要做的事：哪些没分组的脸归进已有的人，哪些没分组的脸聚成新组。
/// <see cref="NewGroups"/> 里每组的 id 从小到大，组按最小的 id 排。
/// </summary>
public sealed record ClusterPlan(IReadOnlyList<(long FaceId, long PersonId)> Assignments, IReadOnlyList<IReadOnlyList<long>> NewGroups);

/// <summary>
/// 分组的参数（默认值见 <see cref="FaceClustering.Faces"/>、<see cref="FaceClustering.Pets"/>）。
/// </summary>
/// <param name="Threshold">层次聚类切在这个相似度上。</param>
/// <param name="AssignThreshold">新脸和一个已有的人全部脸的平均相似度够这个就归进去。</param>
/// <param name="StrongThreshold">或者：这个人至少 <paramref name="StrongMinFaces"/> 张脸，新脸和其中最像的 3 张的平均相似度够这个。</param>
/// <param name="LooseCohesion">新组两两的平均相似度低于这个时用 <paramref name="SplitThreshold"/> 再分一次；null 不分。</param>
/// <param name="MinMemberSimilarity">新组里每张脸和其余的平均相似度至少这么多：不够的（最不像的先）拿出来，留给以后聚；null 不查。</param>
/// <param name="MaxGeneric">和「普通脸」方向（<see cref="FaceGeneric"/>）的相似度够这个的脸不参与分组（不归、不聚）；null 不查（猫狗）。</param>
/// <param name="DuplicateSimilarity">相似度够这个的脸算「同一张照片」（存了几份、截屏和原图、连拍），聚类时只算一张；null 不合。</param>
/// <param name="MergeTopSimilarity">两个组之间最像的 <see cref="FaceClustering.MergeTopPairs"/> 对平均够这个（整体平均也够 <paramref name="Threshold"/>）就合并；null 不合并。</param>
public sealed record ClusterOptions(
    float Threshold, float AssignThreshold, float StrongThreshold, int StrongMinFaces,
    float? LooseCohesion = null, float SplitThreshold = 0, float? MinMemberSimilarity = null, float? MergeTopSimilarity = null, float? MaxGeneric = null,
    float? DuplicateSimilarity = null,
    int MinGroupSize = FaceClustering.MinGroupSize, int MaxClusterInput = FaceClustering.MaxClusterInput);

/// <summary>
/// 分组（式样书 docs/design/people-pets.md 第 5 节）。纯计算，不碰数据库，结果只由输入决定（排序、平局按 id）。
/// <list type="bullet">
/// <item>没分组的脸先和每个已有的人比：和这个人全部脸的平均相似度够 <see cref="ClusterOptions.AssignThreshold"/>，
/// 或者（照片多的人）和最像的 <see cref="TopK"/> 张够 <see cref="ClusterOptions.StrongThreshold"/>（小孩长大、换了发型：
/// 只像这个人的一部分照片），就归进去；被用户拒绝过（「这不是 ××」）的人不归。</item>
/// <item>剩下的做层次聚类（平均连接、余弦距离），至少 <see cref="MinGroupSize"/> 张成新组；人脸里松散的组再分一次。</item>
/// <item>已经归了组的脸不动：用户确认、合并过的不会被拆开，组的 id 也不变。</item>
/// </list>
/// 第 3 步在自己的图库上看到：卡通、漫画、插画的脸互相都「有点像」，按 0.36 会把不同的角色聚成几十张的大组
/// （两两平均相似度 0.39–0.47），真人的组一般在 0.5 以上。所以人脸的组要「够紧」（0.48），
/// 归进已有的人也要同样紧，不然拆开的碎片下一轮又会把别的卡通脸吸回去。
/// 新组里的每张脸也要够得上「归进这个组」的条件：平均连接只看两组之间的平均，一个大组会吸进
/// 和它平均只有 0.37–0.42 的脸或小组（另一个人、几个婴儿），所以聚完以后把这样的脸拿出来。
/// </summary>
public static class FaceClustering
{
    /// <summary>人脸：OpenCV 给的 SFace 阈值，第 0 步在自己的图库上核对过。</summary>
    public const float FaceThreshold = 0.36f;
    /// <summary>猫狗（DINOv2）：第 0 步定的，宁可分开让用户合并。</summary>
    public const float PetThreshold = 0.6f;
    /// <summary>少于这么多张不成组（留在「没分组」里，以后再聚）。显示的门槛（人 5、宠物 8）在人物页上。</summary>
    public const int MinGroupSize = 3;
    /// <summary>一次最多聚这么多张没分组的（距离矩阵 n²/2 个 float：5000 张约 50 MB）。多出来的下一轮再聚。</summary>
    public const int MaxClusterInput = 5000;
    public const int TopK = 3;

    public static readonly ClusterOptions Faces = new(FaceThreshold, AssignThreshold: 0.48f, StrongThreshold: 0.55f, StrongMinFaces: 6,
        LooseCohesion: 0.48f, SplitThreshold: 0.5f, MinMemberSimilarity: 0.48f, MergeTopSimilarity: 0.75f,
        MaxGeneric: FaceGeneric.MaxGenericSimilarity, DuplicateSimilarity: DefaultDuplicateSimilarity);
    public const int MergeTopPairs = 5;
    /// <summary>
    /// 相似度够这个的两张脸算「同一张照片」（同一张照片存了几份、截屏和原图）：聚类时只算一张，聚完再放回组里。
    /// 第 3 步实测：一组 7 张小脸（球上的卡通、雕像、截屏里的插画……）里有两对是同一张照片存了两份，
    /// 每对相似度 1.0，把每张脸「和其余的平均」抬高了 0.17，就过了 0.48 的检查。
    /// </summary>
    public const float DefaultDuplicateSimilarity = 0.95f;
    /// <summary>聚完、拿出不够像的脸以后，用拿出来的再聚几次（每次都更少）。</summary>
    private const int MaxReclusterPasses = 3;
    public static readonly ClusterOptions Pets = new(PetThreshold, AssignThreshold: PetThreshold, StrongThreshold: PetThreshold + 0.1f, StrongMinFaces: 6,
        DuplicateSimilarity: DefaultDuplicateSimilarity);

    public static ClusterOptions OptionsOf(FaceKind kind) => kind == FaceKind.Person ? Faces : Pets;

    /// <summary>
    /// 算一次分组。<paramref name="rejected"/>：脸 id → 拒绝过的人。已有的人按这一轮开始时的样子比
    /// （这一轮归进去的不影响这一轮别的脸），所以结果和脸的顺序无关。
    /// </summary>
    public static ClusterPlan Plan(IReadOnlyList<ClusterFace> unassigned, IReadOnlyList<ClusterPerson> persons, ClusterOptions o,
        IReadOnlyDictionary<long, IReadOnlySet<long>>? rejected = null)
    {
        var profiles = Profiles(persons);
        var assignments = new List<(long, long)>();
        var rest = new List<ClusterFace>();
        foreach (var f in unassigned.OrderBy(f => f.Id))
        {
            if (o.MaxGeneric is { } maxGeneric && FaceGeneric.Similarity(f.Vector) >= maxGeneric) continue;
            var rej = rejected is not null && rejected.TryGetValue(f.Id, out var r) ? r : null;
            if (BestPerson(f.Vector, profiles, o, rej) is { } pid) assignments.Add((f.Id, pid));
            else rest.Add(f);
        }
        if (rest.Count > o.MaxClusterInput) rest = rest.Take(o.MaxClusterInput).ToList();
        // 同一张照片的几份只留一张（id 最小的）去聚，聚完把其余的放回它所在的组
        var copies = o.DuplicateSimilarity is { } dup ? Duplicates(rest, dup) : rest.ToDictionary(f => f.Id, f => new List<long> { f.Id });
        var groups = new List<IReadOnlyList<long>>();
        var pool = rest.Where(f => copies.ContainsKey(f.Id)).ToList();
        for (int pass = 0; pass < MaxReclusterPasses && pool.Count >= o.MinGroupSize; pass++)
        {
            var found = Cluster(pool, o.Threshold, o.MinGroupSize);
            if (o.LooseCohesion is { } loose) found = SplitLoose(found, pool, loose, o.SplitThreshold, o.MinGroupSize);
            if (o.MinMemberSimilarity is not { } minSim) { groups.AddRange(found); break; }
            var byId = pool.ToDictionary(f => f.Id);
            var removed = new List<ClusterFace>();
            foreach (var g in found)
            {
                var kept = TrimOutliers(g.Select(id => byId[id]).ToList(), minSim);
                if (kept.Count >= o.MinGroupSize) groups.Add(kept.Select(f => f.Id).ToList());
                else kept.Clear();
                var keptIds = kept.Select(f => f.Id).ToHashSet();
                removed.AddRange(g.Where(id => !keptIds.Contains(id)).Select(id => byId[id]));
            }
            if (removed.Count == 0) break;
            pool = removed;
        }
        groups = groups.Select(g => (IReadOnlyList<long>)g.SelectMany(id => copies[id]).Order().ToList()).ToList();
        groups.Sort((x, y) => x[0].CompareTo(y[0]));
        return new ClusterPlan(assignments, groups);
    }

    /// <summary>
    /// 把几乎一样的脸（相似度 ≥ <paramref name="minSimilarity"/>，传递）归到一起：代表（id 最小的）→ 这一份的全部 id（含自己）。
    /// </summary>
    public static Dictionary<long, List<long>> Duplicates(IReadOnlyList<ClusterFace> faces, float minSimilarity = DefaultDuplicateSimilarity)
    {
        var sorted = faces.OrderBy(f => f.Id).ToArray();
        var parent = new int[sorted.Length];
        for (int i = 0; i < parent.Length; i++) parent[i] = i;
        int Find(int i) { while (parent[i] != i) i = parent[i] = parent[parent[i]]; return i; }
        for (int i = 0; i < sorted.Length; i++)
            for (int j = i + 1; j < sorted.Length; j++)
                if (Dot(sorted[i].Vector, sorted[j].Vector) >= minSimilarity)
                {
                    int a = Find(i), b = Find(j);
                    if (a != b) { if (a < b) parent[b] = a; else parent[a] = b; }
                }
        var result = new Dictionary<long, List<long>>();
        for (int i = 0; i < sorted.Length; i++)
        {
            long rep = sorted[Find(i)].Id;
            if (!result.TryGetValue(rep, out var list)) result[rep] = list = [];
            list.Add(sorted[i].Id);
        }
        return result;
    }

    /// <summary>
    /// 哪些已有的组其实是同一个人（第 3 步实测：同一位女士的证件照和生活照分成了两组，两组整体平均只有 0.40，
    /// 但最像的几对 0.87：证件照在两组里都有）。两组之间最像的 <see cref="MergeTopPairs"/> 对平均 ≥
    /// <see cref="ClusterOptions.MergeTopSimilarity"/>、整体平均 ≥ <see cref="ClusterOptions.Threshold"/> 时合并。
    /// 两个都起了名字的不合并；<paramref name="forbidden"/> 里的（某个组里有脸被用户说过「这不是」另一个组）不合并。
    /// 按相似度从高到低并，并进起了名字的那个，都没名字时并进 id 小的。返回 (从, 并进)。
    /// </summary>
    public static List<(long From, long Into)> PlanMerges(IReadOnlyList<ClusterPerson> persons, ClusterOptions o,
        IReadOnlySet<long>? named = null, IReadOnlySet<(long, long)>? forbidden = null)
    {
        if (o.MergeTopSimilarity is not { } minTop) return [];
        var ps = persons.Where(p => p.Vectors.Count > 0).OrderBy(p => p.Id).ToList();
        var sums = ps.Select(p =>
        {
            var sum = new double[p.Vectors[0].Length];
            foreach (var v in p.Vectors) for (int i = 0; i < sum.Length; i++) sum[i] += v[i];
            return sum;
        }).ToList();
        var pairs = new List<(int A, int B, double Top)>();
        Span<double> top = stackalloc double[MergeTopPairs];
        for (int a = 0; a < ps.Count; a++)
            for (int b = a + 1; b < ps.Count; b++)
            {
                if (forbidden is not null && (forbidden.Contains((ps[a].Id, ps[b].Id)) || forbidden.Contains((ps[b].Id, ps[a].Id)))) continue;
                double dot = 0;
                for (int i = 0; i < sums[a].Length; i++) dot += sums[a][i] * sums[b][i];
                if (dot / ((double)ps[a].Vectors.Count * ps[b].Vectors.Count) < o.Threshold) continue;
                top.Fill(double.NegativeInfinity);
                foreach (var x in ps[a].Vectors)
                    foreach (var y in ps[b].Vectors)
                    {
                        double c = Dot(x, y);
                        if (c <= top[^1]) continue;
                        int k = top.Length - 1;
                        while (k > 0 && top[k - 1] < c) { top[k] = top[k - 1]; k--; }
                        top[k] = c;
                    }
                int n = Math.Min(MergeTopPairs, ps[a].Vectors.Count * ps[b].Vectors.Count);
                double t = 0;
                for (int k = 0; k < n; k++) t += top[k];
                if (t / n >= minTop) pairs.Add((a, b, t / n));
            }
        // 并查集：每个集合的代表是要并进的那个（起了名字的，或 id 最小的）
        var parent = Enumerable.Range(0, ps.Count).ToArray();
        int Find(int i) { while (parent[i] != i) i = parent[i] = parent[parent[i]]; return i; }
        bool Named(int i) => named is not null && named.Contains(ps[i].Id);
        foreach (var (a, b, _) in pairs.OrderByDescending(x => x.Top).ThenBy(x => x.A).ThenBy(x => x.B))
        {
            int ra = Find(a), rb = Find(b);
            if (ra == rb || (Named(ra) && Named(rb))) continue;
            bool keepA = Named(ra) || (!Named(rb) && ra < rb);
            if (keepA) parent[rb] = ra; else parent[ra] = rb;
        }
        var merges = new List<(long, long)>();
        for (int i = 0; i < ps.Count; i++)
            if (Find(i) != i) merges.Add((ps[i].Id, ps[Find(i)].Id));
        return merges;
    }

    /// <summary>
    /// 一组里和其余的平均相似度最低的那张，低于 <paramref name="minSim"/> 就拿出来，重复到都够（或只剩一张）。返回留下的（按 id）。
    /// </summary>
    public static List<ClusterFace> TrimOutliers(IReadOnlyList<ClusterFace> group, float minSim)
    {
        var members = group.OrderBy(f => f.Id).ToList();
        if (members.Count < 2) return members;
        var sum = new double[members[0].Vector.Length];
        foreach (var f in members)
            for (int i = 0; i < sum.Length; i++) sum[i] += f.Vector[i];
        while (members.Count >= 2)
        {
            int worst = -1;
            double worstMean = double.MaxValue;
            for (int m = 0; m < members.Count; m++)
            {
                var v = members[m].Vector;
                double dot = 0, self = 0;
                for (int i = 0; i < sum.Length; i++) { dot += sum[i] * v[i]; self += (double)v[i] * v[i]; }
                double mean = (dot - self) / (members.Count - 1);
                if (mean < worstMean) { worstMean = mean; worst = m; }   // 平局取 id 小的
            }
            if (worstMean >= minSim) break;
            var w = members[worst].Vector;
            for (int i = 0; i < sum.Length; i++) sum[i] -= w[i];
            members.RemoveAt(worst);
        }
        return members;
    }

    public static ClusterPlan Plan(FaceKind kind, IReadOnlyList<ClusterFace> unassigned, IReadOnlyList<ClusterPerson> persons,
        IReadOnlyDictionary<long, IReadOnlySet<long>>? rejected = null) => Plan(unassigned, persons, OptionsOf(kind), rejected);

    /// <summary>平均相似度不到 <paramref name="loose"/> 的组用 <paramref name="split"/> 再聚一次，留下够大的小组。</summary>
    private static List<IReadOnlyList<long>> SplitLoose(List<IReadOnlyList<long>> groups, List<ClusterFace> faces, float loose, float split, int minSize)
    {
        var byId = faces.ToDictionary(f => f.Id);
        var result = new List<IReadOnlyList<long>>();
        foreach (var g in groups)
        {
            var members = g.Select(id => byId[id]).ToList();
            if (Cohesion(members) >= loose) result.Add(g);
            else result.AddRange(Cluster(members, split, minSize));
        }
        result.Sort((x, y) => x[0].CompareTo(y[0]));
        return result;
    }

    /// <summary>两两的平均相似度（= 和不归一化的平均向量的点积，去掉自己和自己）。</summary>
    public static double Cohesion(IReadOnlyList<ClusterFace> faces)
    {
        int n = faces.Count;
        if (n < 2) return 1;
        var sum = new double[faces[0].Vector.Length];
        double self = 0;
        foreach (var f in faces)
            for (int i = 0; i < sum.Length; i++) { sum[i] += f.Vector[i]; self += (double)f.Vector[i] * f.Vector[i]; }
        double total = 0;
        foreach (var x in sum) total += x * x;
        return (total - self) / ((double)n * (n - 1));
    }

    /// <summary>平均连接层次聚类（最近邻链，O(n²)），切在相似度 <paramref name="threshold"/> 上；只返回至少 <paramref name="minSize"/> 张的组。</summary>
    public static List<IReadOnlyList<long>> Cluster(IReadOnlyList<ClusterFace> items, float threshold, int minSize)
    {
        var sorted = items.OrderBy(f => f.Id).ToArray();
        int n = sorted.Length;
        var groups = new List<IReadOnlyList<long>>();
        if (n == 0 || n < minSize) return groups;

        var parent = new int[n];
        for (int i = 0; i < n; i++) parent[i] = i;
        int Find(int i) { while (parent[i] != i) i = parent[i] = parent[parent[i]]; return i; }

        if (n > 1)
        {
            // 上三角的距离（1 − 余弦）
            var d = new float[(long)n * (n - 1) / 2];
            long Idx(int i, int j) { if (i > j) (i, j) = (j, i); return (long)i * n - (long)i * (i + 1) / 2 + (j - i - 1); }
            for (int i = 0; i < n; i++)
            {
                var a = sorted[i].Vector;
                for (int j = i + 1; j < n; j++) d[Idx(i, j)] = 1 - Dot(a, sorted[j].Vector);
            }
            double cut = 1 - threshold;
            var size = new int[n];
            Array.Fill(size, 1);
            var active = new bool[n];
            Array.Fill(active, true);
            int left = n, firstActive = 0;
            var chain = new List<int>();
            while (left > 1)
            {
                if (chain.Count == 0)
                {
                    while (!active[firstActive]) firstActive++;
                    chain.Add(firstActive);
                }
                int a = chain[^1], prev = chain.Count >= 2 ? chain[^2] : -1, best = -1;
                float bd = float.MaxValue;
                // 平局时优先链上的前一个（保证链会停下来），其次 id 小的
                for (int k = 0; k < n; k++)
                {
                    if (!active[k] || k == a) continue;
                    float dk = d[Idx(a, k)];
                    if (dk < bd || (dk == bd && k == prev)) { bd = dk; best = k; }
                }
                if (best == prev)
                {
                    chain.RemoveRange(chain.Count - 2, 2);
                    // 平均连接满足单调性：高度 ≤ cut 的合并恰好组成切在 cut 上的各组
                    if (bd <= cut) parent[Find(best)] = Find(a);
                    int na = size[a], nb = size[best];
                    for (int k = 0; k < n; k++)
                    {
                        if (!active[k] || k == a || k == best) continue;
                        d[Idx(a, k)] = (na * d[Idx(a, k)] + nb * d[Idx(best, k)]) / (na + nb);
                    }
                    size[a] = na + nb;
                    active[best] = false;
                    left--;
                }
                else chain.Add(best);
            }
        }

        foreach (var g in Enumerable.Range(0, n).GroupBy(Find))
        {
            if (g.Count() < minSize) continue;
            groups.Add(g.Select(i => sorted[i].Id).Order().ToList());
        }
        groups.Sort((x, y) => x[0].CompareTo(y[0]));
        return groups;
    }

    /// <summary>「可能也是 ××」：比归组的条件差多少以内的没分组的脸（式样书第 5 节：阈值 − 0.08）。</summary>
    public const float SuggestMargin = 0.08f;

    /// <summary>
    /// 「可能也是 ××」（式样书第 5 节）：没分组的脸里和这个人差一点就够归进去的，按接近程度从高到低（平局按 id）。
    /// 接近程度 = max(平均相似度 − 归组阈值, 和最像的几张的平均 − 「像一部分」的阈值)，≥ −margin 的列出来。
    /// 被说过「这不是」这个人的、「普通脸」不列。
    /// </summary>
    public static List<(long FaceId, double Score)> Suggest(ClusterPerson person, IReadOnlyList<ClusterFace> unassigned, ClusterOptions o,
        IReadOnlyDictionary<long, IReadOnlySet<long>>? rejected = null, float margin = SuggestMargin)
    {
        var list = new List<(long, double)>();
        if (person.Vectors.Count == 0) return list;
        var profile = new Profile(person);
        foreach (var f in unassigned)
        {
            if (rejected is not null && rejected.TryGetValue(f.Id, out var rej) && rej.Contains(person.Id)) continue;
            if (o.MaxGeneric is { } maxGeneric && FaceGeneric.Similarity(f.Vector) >= maxGeneric) continue;
            var (mean, top) = profile.Similarity(f.Vector, o.StrongMinFaces);
            double score = mean - o.AssignThreshold;
            if (top > -1) score = Math.Max(score, top - o.StrongThreshold);
            if (score >= -margin) list.Add((f.Id, score));
        }
        list.Sort((a, b) => a.Item2 != b.Item2 ? b.Item2.CompareTo(a.Item2) : a.Item1.CompareTo(b.Item1));
        return list;
    }

    /// <summary>一张脸该归进哪个已有的人（没有够像的返回 null）。先按平均相似度挑，都不够时再看「像一部分」。</summary>
    public static long? BestPerson(float[] v, IReadOnlyList<ClusterPerson> persons, ClusterOptions o, IReadOnlySet<long>? rejected = null) =>
        BestPerson(v, Profiles(persons), o, rejected);

    private static List<Profile> Profiles(IReadOnlyList<ClusterPerson> persons) =>
        persons.Where(p => p.Vectors.Count > 0).OrderBy(p => p.Id).Select(p => new Profile(p)).ToList();

    private static long? BestPerson(float[] v, List<Profile> profiles, ClusterOptions o, IReadOnlySet<long>? rejected)
    {
        long? byMean = null, byTop = null;
        double bestMean = o.AssignThreshold, bestTop = o.StrongThreshold;
        foreach (var p in profiles)
        {
            if (rejected is not null && rejected.Contains(p.Id)) continue;
            var (mean, top) = p.Similarity(v, o.StrongMinFaces);
            if (mean >= bestMean && (byMean is null || mean > bestMean)) { bestMean = mean; byMean = p.Id; }
            if (top >= bestTop && (byTop is null || top > bestTop)) { bestTop = top; byTop = p.Id; }
        }
        return byMean ?? byTop;
    }

    private static float Dot(float[] a, float[] b)
    {
        double s = 0;
        for (int i = 0; i < a.Length; i++) s += a[i] * b[i];
        return (float)s;
    }

    private sealed class Profile
    {
        public long Id { get; }
        private readonly IReadOnlyList<float[]> _vectors;
        private readonly double[] _sum;

        public Profile(ClusterPerson p)
        {
            Id = p.Id;
            _vectors = p.Vectors;
            _sum = new double[p.Vectors[0].Length];
            foreach (var v in p.Vectors)
                for (int i = 0; i < _sum.Length; i++) _sum[i] += v[i];
        }

        /// <summary>和全部脸的平均相似度；和最像的 TopK 张的平均相似度（不到 <paramref name="minFaces"/> 张时为 −1：只靠平均）。</summary>
        public (double Mean, double Top) Similarity(float[] v, int minFaces)
        {
            double s = 0;
            for (int i = 0; i < _sum.Length; i++) s += _sum[i] * v[i];
            double mean = s / _vectors.Count;
            if (_vectors.Count < Math.Max(TopK, minFaces)) return (mean, -1);
            Span<double> top = stackalloc double[TopK];
            top.Fill(double.NegativeInfinity);
            foreach (var u in _vectors)
            {
                double c = Dot(u, v);
                if (c <= top[TopK - 1]) continue;
                int k = TopK - 1;
                while (k > 0 && top[k - 1] < c) { top[k] = top[k - 1]; k--; }
                top[k] = c;
            }
            double t = 0;
            foreach (var c in top) t += c;
            return (mean, t / TopK);
        }
    }
}
