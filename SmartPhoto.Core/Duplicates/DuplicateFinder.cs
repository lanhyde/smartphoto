namespace SmartPhoto.Core.Duplicates;

/// <summary>
/// 把图库里的照片分成三类重复组（式样书 docs/design/duplicates.md 第 3 节）。纯计算，不碰数据库和文件。
///
/// 一张照片只放在一个组里，按优先级一类一类找：
///   1. 完全相同：大小和快速指纹相同。每组推荐保留的那张作为「代表」，其余几份不再参加后面两类。
///   2. 不同版本：代表之间粗 pHash 距离 ≤ 4、细 pHash 距离 ≤ 10、宽高比（转正后）差 &lt; 2%。两张都有拍摄时间（EXIF）时拍摄时间必须相同
///      （副本和编辑版保留原来的拍摄时间；时间不同就是两次拍摄，比如连拍，交给「相似」）；
///      有一张没有拍摄时间（微信等去掉了 EXIF）时时间不限。同样只留代表参加第 3 类。
///   3. 相似：只看有拍摄时间（EXIF / 视频元数据）的照片；拍摄时间相差 ≤ 3 秒且距离 ≤ 20，
///      或相差 ≤ 60 秒且距离 ≤ 12，就连在一起；一组从第一张起超过 5 分钟就断开。
/// 视频只参加「完全相同」；截屏只参加「完全相同」；pHash 不可比较或失败的只参加「完全相同」。
/// 「不是重复」记过的照片对、同一文件夹里同名的 RAW + JPEG 不会被直接连在一起。
/// 放大和卡通化的照片（「原名_2x」「原名_toon_3d」等，原图还在旁边）只参加「完全相同」：不然会和原图算成一组，推荐删掉其中一张
///（docs/design/upscale.md 第 4 节、cartoon-generative.md 第 6 节）。
/// </summary>
public static class DuplicateFinder
{
    public const int VersionMaxDistance = PerceptualHash.VersionMaxDistance;
    public const double MaxAspectDifference = 0.02;

    /// <summary>连拍：拍摄时间相差不超过这么多秒时，距离放宽到 <see cref="BurstMaxDistance"/>。</summary>
    public const double BurstSeconds = 3;
    public const int BurstMaxDistance = 20;
    public const double SimilarSeconds = 60;
    public const int SimilarMaxDistance = 12;
    /// <summary>一组「相似」从第一张到最后一张最多跨多少秒（防止单链接把一下午的照片连成一串）。</summary>
    public const double SimilarGroupSpanSeconds = 300;

    // 「不同版本」的分段索引：距离 ≤ 4 时 5 段里至少有一段完全相同（鸽笼原理）
    private static readonly int[] s_segmentBits = [13, 13, 13, 13, 12];

    /// <summary>
    /// 分组。返回顺序：完全相同、不同版本、相似；同一类里新的在前。
    /// </summary>
    /// <param name="ignoredPairs">「不是重复」的照片对，小的 id 在前（<c>LibraryDatabase.GetIgnoredDuplicatePairs</c>）。</param>
    /// <param name="importRoot">导入目标根文件夹，推荐保留时用（<see cref="KeepAdvisor"/>）。</param>
    public static IReadOnlyList<DuplicateGroup> Find(
        IReadOnlyList<DuplicateCandidate> candidates,
        IReadOnlySet<(long A, long B)>? ignoredPairs = null,
        string? importRoot = null)
    {
        var ignored = ignoredPairs ?? new HashSet<(long, long)>();
        bool CanLink(DuplicateCandidate a, DuplicateCandidate b) =>
            !ignored.Contains(a.Id < b.Id ? (a.Id, b.Id) : (b.Id, a.Id)) && !IsRawJpegPair(a, b);

        var consumed = new HashSet<long>();
        var identical = FindIdentical(candidates, CanLink, importRoot, consumed);

        var derived = DerivedIds(candidates);
        var pool = candidates.Where(c => !consumed.Contains(c.Id) && !derived.Contains(c.Id)).ToList();
        var versions = FindVersions(pool.Where(IsHashable).ToList(), CanLink, importRoot, consumed);

        var similarPool = pool.Where(c => !consumed.Contains(c.Id) && IsHashable(c) && c.HasCaptureTime).ToList();
        var similar = FindSimilar(similarPool, CanLink, importRoot);

        return [.. NewestFirst(identical), .. NewestFirst(versions), .. NewestFirst(similar)];
    }

    private static IEnumerable<DuplicateGroup> NewestFirst(List<DuplicateGroup> groups) =>
        groups.OrderByDescending(g => g.FirstTakenAt).ThenBy(g => g.Members[0].Id);

    /// <summary>能参加「不同版本」和「相似」：照片、不是截屏、pHash 有效。</summary>
    private static bool IsHashable(DuplicateCandidate c) => !c.IsVideo && !c.IsScreenshot && c.PhashState == PhashState.Ready;

    private static List<DuplicateGroup> FindIdentical(
        IReadOnlyList<DuplicateCandidate> candidates, Func<DuplicateCandidate, DuplicateCandidate, bool> canLink,
        string? importRoot, HashSet<long> consumed)
    {
        var groups = new List<DuplicateGroup>();
        var buckets = candidates
            .Where(c => c.ContentFingerprint is { Length: > 0 })
            .GroupBy(c => (c.FileSize, Convert.ToHexString(c.ContentFingerprint!)))
            .Where(g => g.Count() > 1);
        foreach (var bucket in buckets)
        {
            var items = bucket.ToList();
            var uf = new UnionFind(items.Count);
            for (int i = 0; i < items.Count; i++)
                for (int j = i + 1; j < items.Count; j++)
                    if (canLink(items[i], items[j])) uf.Union(i, j);
            foreach (var comp in uf.Components(2))
                groups.Add(Collapse(DuplicateKind.Identical, comp.Select(i => items[i]), importRoot, consumed));
        }
        return groups;
    }

    private static List<DuplicateGroup> FindVersions(
        List<DuplicateCandidate> items, Func<DuplicateCandidate, DuplicateCandidate, bool> canLink,
        string? importRoot, HashSet<long> consumed)
    {
        var uf = new UnionFind(items.Count);
        var compared = new HashSet<(int, int)>();
        int shift = 0;
        foreach (var bits in s_segmentBits)
        {
            ulong mask = (1UL << bits) - 1;
            var buckets = new Dictionary<ulong, List<int>>();
            for (int i = 0; i < items.Count; i++)
            {
                var key = (items[i].Phash >> shift) & mask;
                if (!buckets.TryGetValue(key, out var list)) buckets[key] = list = [];
                list.Add(i);
            }
            foreach (var list in buckets.Values)
                for (int x = 0; x < list.Count; x++)
                    for (int y = x + 1; y < list.Count; y++)
                    {
                        int i = list[x], j = list[y];
                        if (!compared.Add((i, j))) continue;
                        DuplicateCandidate a = items[i], b = items[j];
                        if (PerceptualHash.Distance(a.Phash, b.Phash) <= VersionMaxDistance
                            && FineHash.Distance(a.PhashFine, b.PhashFine) <= PerceptualHash.VersionMaxFineDistance
                            && SameAspect(a, b)
                            && SameShot(a, b) && canLink(a, b))
                            uf.Union(i, j);
                    }
            shift += bits;
        }
        return uf.Components(2)
            .Select(comp => Collapse(DuplicateKind.Version, comp.Select(i => items[i]), importRoot, consumed))
            .ToList();
    }

    private static List<DuplicateGroup> FindSimilar(
        List<DuplicateCandidate> pool, Func<DuplicateCandidate, DuplicateCandidate, bool> canLink, string? importRoot)
    {
        var items = pool.OrderBy(c => c.TakenAt).ThenBy(c => c.Id).ToList();
        var uf = new UnionFind(items.Count);
        for (int i = 0; i < items.Count; i++)
            for (int j = i + 1; j < items.Count; j++)
            {
                double dt = (items[j].TakenAt - items[i].TakenAt).TotalSeconds;
                if (dt > SimilarSeconds) break;
                int d = PerceptualHash.Distance(items[i].Phash, items[j].Phash);
                bool linked = (dt <= BurstSeconds && d <= BurstMaxDistance) || d <= SimilarMaxDistance;
                if (linked && canLink(items[i], items[j])) uf.Union(i, j);
            }

        var groups = new List<DuplicateGroup>();
        foreach (var comp in uf.Components(2))
        {
            // 组件里的下标已经按时间排好；从第一张起超过 5 分钟就断开
            var current = new List<DuplicateCandidate>();
            foreach (var c in comp.Select(i => items[i]))
            {
                if (current.Count > 0 && (c.TakenAt - current[0].TakenAt).TotalSeconds > SimilarGroupSpanSeconds)
                {
                    if (current.Count > 1) groups.Add(KeepAdvisor.Build(DuplicateKind.Similar, current, importRoot));
                    current = [];
                }
                current.Add(c);
            }
            if (current.Count > 1) groups.Add(KeepAdvisor.Build(DuplicateKind.Similar, current, importRoot));
        }
        return groups;
    }

    /// <summary>建组，并把除了代表（推荐保留的第一张）以外的都标成已用掉。</summary>
    private static DuplicateGroup Collapse(DuplicateKind kind, IEnumerable<DuplicateCandidate> members, string? importRoot, HashSet<long> consumed)
    {
        var g = KeepAdvisor.Build(kind, members, importRoot);
        foreach (var m in g.Members.Skip(1)) consumed.Add(m.Id);
        return g;
    }

    /// <summary>
    /// 可能是同一次拍摄：有一张没有拍摄时间，或者两张的拍摄时间相同（EXIF 精确到秒，差 1 秒以内）。
    /// 真机图库里同一秒前后的连拍距离也常常 ≤ 4，没有这一条会被当成「不同版本」默认勾选（第 2 步实测）。
    /// </summary>
    internal static bool SameShot(DuplicateCandidate a, DuplicateCandidate b) =>
        !a.HasCaptureTime || !b.HasCaptureTime || Math.Abs((a.TakenAt - b.TakenAt).TotalSeconds) < 1;

    /// <summary>
    /// 宽高比差不多。宽高已经按 EXIF 方向转正，所以横图和竖图不算一样（第 2 步：按长边 / 短边比较时，
    /// 800×623 的横图和 600×775 的竖图被当成了同一张）。读不到尺寸的不挡。
    /// </summary>
    internal static bool SameAspect(DuplicateCandidate a, DuplicateCandidate b)
    {
        if (a.Width is not > 0 || a.Height is not > 0 || b.Width is not > 0 || b.Height is not > 0) return true;
        double ra = (double)a.Width.Value / a.Height.Value;
        double rb = (double)b.Width.Value / b.Height.Value;
        return Math.Abs(ra - rb) / ra < MaxAspectDifference;
    }

    /// <summary>同一文件夹里、同名但后缀不同、其中一个是 RAW：相机的 RAW + JPEG 模式，不算重复。</summary>
    internal static bool IsRawJpegPair(DuplicateCandidate a, DuplicateCandidate b) =>
        a.FolderId == b.FolderId
        && !string.Equals(a.Format, b.Format, StringComparison.OrdinalIgnoreCase)
        && (KeepAdvisor.IsRaw(a.Format) || KeepAdvisor.IsRaw(b.Format))
        && string.Equals(Stem(a.RelativePath), Stem(b.RelativePath), StringComparison.OrdinalIgnoreCase);

    /// <summary>
    /// 旁边有原图的放大、卡通照片（<see cref="DerivedNaming"/>）。整张拿出来，不是只断开它和原图：
    /// 不然原图的另一个版本（比如聊天软件压过的）会把两张又连进同一组。做过两次的（放大再放大、卡通再放大）也算。
    /// </summary>
    private static HashSet<long> DerivedIds(IReadOnlyList<DuplicateCandidate> candidates)
    {
        var photos = candidates.Where(c => !c.IsVideo).Select(c => (c.Id, c.FolderId, Stem: Stem(c.RelativePath))).ToList();
        var derived = photos.Where(p => DerivedNaming.SourceStem(p.Stem) is not null).ToList();
        if (derived.Count == 0) return [];
        var names = photos.Select(p => (p.FolderId, p.Stem.ToUpperInvariant())).ToHashSet();
        var result = new HashSet<long>();
        foreach (var (id, folder, stem) in derived)
            for (var s = DerivedNaming.SourceStem(stem); s is not null; s = DerivedNaming.SourceStem(s))
                if (names.Contains((folder, s.ToUpperInvariant()))) { result.Add(id); break; }
        return result;
    }

    private static string Stem(string relativePath) =>
        Path.Combine(Path.GetDirectoryName(relativePath) ?? "", Path.GetFileNameWithoutExtension(relativePath));

    private sealed class UnionFind(int n)
    {
        private readonly int[] _parent = Enumerable.Range(0, n).ToArray();

        public int Find(int x)
        {
            while (_parent[x] != x) x = _parent[x] = _parent[_parent[x]];
            return x;
        }

        public void Union(int a, int b)
        {
            int ra = Find(a), rb = Find(b);
            if (ra != rb) _parent[Math.Max(ra, rb)] = Math.Min(ra, rb);
        }

        /// <summary>至少有 <paramref name="minSize"/> 个成员的组件；每个组件里的下标按从小到大排。</summary>
        public IEnumerable<List<int>> Components(int minSize) =>
            Enumerable.Range(0, _parent.Length).GroupBy(Find).Where(g => g.Count() >= minSize).Select(g => g.Order().ToList());
    }
}
