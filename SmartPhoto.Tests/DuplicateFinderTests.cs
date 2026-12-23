using SmartPhoto.Core;
using SmartPhoto.Core.Duplicates;

namespace SmartPhoto.Tests;

/// <summary>分组规则（式样书 docs/design/duplicates.md 第 3 节）和推荐保留（第 4 节）。数据都是手写的候选，不碰数据库。</summary>
public sealed class DuplicateFinderTests
{
    private static readonly DateTime T0 = new(2026, 5, 31, 14, 0, 0);

    /// <summary>一张普通照片：有 EXIF 时间、4032×3024、jpg、pHash 有效。不给哈希时按 id 生成一个随机的（和别的照片都不像）。</summary>
    private static DuplicateCandidate C(long id, double seconds = 0, ulong? hash = null, string? rel = null) => new()
    {
        Id = id,
        FolderId = 1,
        FolderPath = @"D:\Photos",
        RelativePath = rel ?? $"IMG_{id:0000}.JPG",
        FileSize = 1_000_000 + id,
        Format = "jpg",
        TakenAt = T0.AddSeconds(seconds),
        TakenAtSource = TakenAtSource.ExifOriginal,
        Width = 4032,
        Height = 3024,
        HasCamera = true,
        PhashState = PhashState.Ready,
        Phash = hash ?? Mix((ulong)id),
        IndexedAtTicks = id,
    };

    private static ulong Mix(ulong x)   // SplitMix64
    {
        x += 0x9E3779B97F4A7C15UL;
        x = (x ^ (x >> 30)) * 0xBF58476D1CE4E5B9UL;
        x = (x ^ (x >> 27)) * 0x94D049BB133111EBUL;
        return x ^ (x >> 31);
    }

    /// <summary>和 <paramref name="h"/> 距离正好 <paramref name="d"/> 的哈希（翻转最高的几位）。</summary>
    private static ulong Near(ulong h, int d)
    {
        for (int i = 0; i < d; i++) h ^= 1UL << (63 - i);
        return h;
    }

    private const ulong A = 0x0123_4567_89AB_CDEFUL;
    private const ulong B = 0xFEDC_BA98_7654_3210UL;   // 和 A 距离 64

    private static string Ids(DuplicateGroup g) => string.Join(",", g.Members.Select(m => m.Id));
    private static DuplicateGroup Single(IReadOnlyList<DuplicateGroup> gs, DuplicateKind kind) => Assert.Single(gs, g => g.Kind == kind);

    // ---------------- 完全相同 ----------------

    [Fact]
    public void Identical_SameSizeAndFingerprint()
    {
        byte[] fp = [1, 2, 3];
        var gs = DuplicateFinder.Find([
            C(1, hash: A) with { FileSize = 500, ContentFingerprint = fp, RelativePath = @"备份\IMG_0001.JPG" },
            C(2, hash: B) with { FileSize = 500, ContentFingerprint = fp },
            C(3, hash: A) with { FileSize = 501, ContentFingerprint = fp },   // 大小不同：不算
            C(4) with { FileSize = 500, ContentFingerprint = [9] },             // 指纹不同：不算
            C(5) with { FileSize = 500 },                                       // 没算指纹（大小唯一时不算）
        ]);
        var g = Assert.Single(gs);
        Assert.Equal(DuplicateKind.Identical, g.Kind);
        Assert.Equal("2,1", Ids(g));   // 路径更短的推荐保留
        Assert.Equal(new HashSet<long> { 2 }, g.KeepIds);
        Assert.Equal(new HashSet<long> { 1 }, g.DefaultCheckedIds);
        Assert.Equal(500, g.RemovableBytes);
    }

    [Fact]
    public void Identical_IncludesVideosAndScreenshots()
    {
        byte[] fp = [7];
        var gs = DuplicateFinder.Find([
            C(1) with { MediaType = MediaType.Video, Format = "mov", ContentFingerprint = fp, FileSize = 9 },
            C(2) with { MediaType = MediaType.Video, Format = "mov", ContentFingerprint = fp, FileSize = 9 },
            C(3) with { IsScreenshot = true, ContentFingerprint = [8], FileSize = 7 },
            C(4) with { IsScreenshot = true, ContentFingerprint = [8], FileSize = 7 },
        ]);
        Assert.Equal(2, gs.Count);
        Assert.All(gs, g => Assert.Equal(DuplicateKind.Identical, g.Kind));
    }

    // ---------------- 不同版本 ----------------

    [Theory]
    [InlineData(0, true)]
    [InlineData(2, true)]
    [InlineData(4, true)]
    [InlineData(6, false)]
    public void Version_DistanceThreshold_AnyTimeApart(int distance, bool grouped)
    {
        var gs = DuplicateFinder.Find([
            C(1, 0, A),
            C(2, 86400 * 800, Near(A, distance)) with { TakenAtSource = TakenAtSource.FileModified, Width = 1008, Height = 756 },
        ]);
        if (grouped) Assert.Equal("1,2", Ids(Single(gs, DuplicateKind.Version)));   // 像素多的推荐保留
        else Assert.Empty(gs);
    }

    [Fact]
    public void Version_NeedsSameAspect()
    {
        Assert.Empty(DuplicateFinder.Find([C(1, 0, A), C(2, 9999, A) with { TakenAtSource = TakenAtSource.FileModified, Width = 3024, Height = 3024 }]));
        // 宽高已经按方向转正：横图和竖图不是同一张
        Assert.Empty(DuplicateFinder.Find([C(1, 0, A), C(2, 9999, A) with { TakenAtSource = TakenAtSource.FileModified, Width = 3024, Height = 4032 }]));
        Assert.Single(DuplicateFinder.Find([C(1, 0, A), C(2, 9999, A) with { TakenAtSource = TakenAtSource.FileModified, Width = 1008, Height = 756 }]));
        Assert.Single(DuplicateFinder.Find([C(1, 0, A), C(2, 9999, A) with { TakenAtSource = TakenAtSource.FileModified, Width = null, Height = null }]));   // 读不到尺寸不挡
    }

    [Theory]
    [InlineData(10, true)]
    [InlineData(12, false)]
    public void Version_NeedsCloseFineHash(int fineDistance, bool grouped)
    {
        // 版面一样、文字不同的页面：粗哈希一样，细哈希差得多
        var fine = new FineHash(fineDistance >= 64 ? ulong.MaxValue : (1UL << fineDistance) - 1, 0, 0, 0);
        var gs = DuplicateFinder.Find([C(1, 0, A) with { TakenAtSource = TakenAtSource.FileModified },
                                       C(2, 1, A) with { PhashFine = fine, TakenAtSource = TakenAtSource.FileModified }]);
        Assert.Equal(grouped, gs.Count == 1);
    }

    [Fact]
    public void Version_DifferentCaptureTimes_AreSimilarNotVersion()
    {
        // 同一场景连拍：粗哈希距离 0，但拍摄时间差 2 秒 → 不是「不同版本」，是「相似」（默认不勾）
        var gs = DuplicateFinder.Find([C(1, 0, A), C(2, 2, A)]);
        Assert.Equal(DuplicateKind.Similar, Assert.Single(gs).Kind);
        // 拍摄时间相同（副本、IMG_E 编辑版）→ 不同版本
        Assert.Equal(DuplicateKind.Version, Assert.Single(DuplicateFinder.Find([C(1, 0, A), C(2, 0, A)])).Kind);
        // 一张没有 EXIF（微信去掉了）→ 时间不限
        Assert.Equal(DuplicateKind.Version, Assert.Single(DuplicateFinder.Find([C(1, 0, A), C(2, 50000, A) with { TakenAtSource = TakenAtSource.FileModified }])).Kind);
    }

    [Fact]
    public void Version_PrefersOriginalFormat_ThenCamera_ThenSize()
    {
        var heic = C(1, 0, A) with { Format = "heic", FileSize = 100 };
        var jpg = C(2, 0, A) with { Format = "jpg", FileSize = 200 };
        Assert.Equal("1,2", Ids(Single(DuplicateFinder.Find([jpg, heic]), DuplicateKind.Version)));

        var noCam = C(3, 0, A) with { HasCamera = false, FileSize = 900 };
        Assert.Equal("2,3", Ids(Single(DuplicateFinder.Find([noCam, jpg]), DuplicateKind.Version)));

        var bigger = C(4, 0, A) with { FileSize = 300 };
        Assert.Equal("4,2", Ids(Single(DuplicateFinder.Find([jpg, bigger]), DuplicateKind.Version)));
    }

    [Fact]
    public void ScreenshotsVideosAndUnhashable_OnlyIdentical()
    {
        Assert.Empty(DuplicateFinder.Find([C(1, 0, A) with { IsScreenshot = true }, C(2, 1, A) with { IsScreenshot = true }]));
        Assert.Empty(DuplicateFinder.Find([C(1, 0, A) with { MediaType = MediaType.Video }, C(2, 1, A) with { MediaType = MediaType.Video }]));
        Assert.Empty(DuplicateFinder.Find([C(1, 0, A) with { PhashState = PhashState.NotComparable }, C(2, 1, A)]));
        Assert.Empty(DuplicateFinder.Find([C(1, 0, A) with { PhashState = PhashState.Failed }, C(2, 1, A)]));
        Assert.Empty(DuplicateFinder.Find([C(1, 0, A) with { PhashState = PhashState.Pending }, C(2, 1, A)]));
    }

    [Fact]
    public void RawPlusJpeg_SameFolderAndName_NotDuplicates()
    {
        var raw = C(1, 0, A) with { Format = "dng", RelativePath = @"2026\IMG_0001.DNG" };
        var jpg = C(2, 0, A) with { RelativePath = @"2026\IMG_0001.JPG" };
        Assert.Empty(DuplicateFinder.Find([raw, jpg]));
        // 不同文件夹的就是普通的「不同版本」，RAW 推荐保留
        Assert.Equal("1,2", Ids(Assert.Single(DuplicateFinder.Find([raw, jpg with { FolderId = 2 }]))));
    }

    [Fact]
    public void Version_SegmentIndex_MatchesBruteForce()
    {
        var rnd = new Random(42);
        var list = new List<DuplicateCandidate>();
        long id = 1;
        for (int i = 0; i < 300; i++)
        {
            ulong h = (ulong)rnd.NextInt64() ^ ((ulong)rnd.Next() << 40);
            list.Add(C(id++, i * 1000.0, h));
            // 一部分照片带一两个随机翻了几位的副本
            for (int k = rnd.Next(3); k > 0; k--)
            {
                ulong v = h;
                for (int f = rnd.Next(7); f > 0; f--) v ^= 1UL << rnd.Next(64);
                list.Add(C(id++, i * 1000.0 + 500, v) with { TakenAtSource = TakenAtSource.FileModified });
            }
        }
        var got = DuplicateFinder.Find(list).Where(g => g.Kind == DuplicateKind.Version)
            .Select(g => string.Join(",", g.Members.Select(m => m.Id).Order())).Order().ToList();

        // 暴力两两比较 + 连通分量
        var parent = list.ToDictionary(c => c.Id, c => c.Id);
        long Root(long x) { while (parent[x] != x) x = parent[x]; return x; }
        for (int i = 0; i < list.Count; i++)
            for (int j = i + 1; j < list.Count; j++)
                if (PerceptualHash.Distance(list[i].Phash, list[j].Phash) <= 4)
                    parent[Root(list[j].Id)] = Root(list[i].Id);
        var expected = list.GroupBy(c => Root(c.Id)).Where(g => g.Count() > 1)
            .Select(g => string.Join(",", g.Select(c => c.Id).Order())).Order().ToList();

        Assert.NotEmpty(expected);
        Assert.Equal(expected, got);
    }

    // ---------------- 相似 ----------------

    [Theory]
    [InlineData(2, 20, true)]     // 连拍：3 秒内放宽到 20
    [InlineData(2, 22, false)]
    [InlineData(10, 18, false)]   // 超过 3 秒只认 ≤ 12
    [InlineData(30, 12, true)]
    [InlineData(60, 10, true)]
    [InlineData(61, 6, false)]    // 超过 60 秒不算相似（距离 ≤ 4 的才会算「不同版本」）
    public void Similar_TwoTiers(double seconds, int distance, bool grouped)
    {
        var gs = DuplicateFinder.Find([C(1, 0, A), C(2, seconds, Near(A, distance))]);
        if (grouped)
        {
            var g = Single(gs, DuplicateKind.Similar);
            Assert.Empty(g.DefaultCheckedIds);   // 相似组默认不勾
        }
        else Assert.Empty(gs);
    }

    [Fact]
    public void Similar_NeedsCaptureTime()
    {
        Assert.Empty(DuplicateFinder.Find([
            C(1, 0, A) with { TakenAtSource = TakenAtSource.FileModified },
            C(2, 1, Near(A, 8)) with { TakenAtSource = TakenAtSource.FileModified },
        ]));
        Assert.Single(DuplicateFinder.Find([
            C(1, 0, A) with { TakenAtSource = TakenAtSource.VideoCreationDate },
            C(2, 1, Near(A, 8)) with { TakenAtSource = TakenAtSource.ExifDigitized },
        ]));
    }

    [Fact]
    public void Similar_NotBrokenByUnrelatedShotInBetween()
    {
        // A、不相干的 B、A'：A 和 A' 仍然分在一组
        var g = Single(DuplicateFinder.Find([C(1, 0, A), C(2, 5, B), C(3, 10, Near(A, 8))]), DuplicateKind.Similar);
        Assert.Equal("1,3", string.Join(",", g.Members.Select(m => m.Id).Order()));
    }

    [Fact]
    public void Similar_ChainSplitsAfterFiveMinutes()
    {
        // 每 50 秒一张、和前一张距离 6：单链接会连成一串，按「从第一张起 5 分钟」断开
        var list = new List<DuplicateCandidate>();
        ulong h = A;
        for (int i = 0; i < 13; i++)
        {
            list.Add(C(i + 1, i * 50, h));
            h ^= 0b111111UL << (i % 9 * 6);   // 每次翻 6 位，和前一张距离 6
        }
        var gs = DuplicateFinder.Find(list);
        Assert.All(gs, g => Assert.Equal(DuplicateKind.Similar, g.Kind));
        Assert.True(gs.Count >= 2);
        Assert.All(gs, g => Assert.True((g.Members.Max(m => m.TakenAt) - g.Members.Min(m => m.TakenAt)).TotalSeconds <= 300));
        Assert.Equal(13, gs.Sum(g => g.Members.Count));
    }

    [Fact]
    public void Similar_PrefersSharpest_ThenAlbum_ThenEarlier()
    {
        // 距离 ≤ 4 但拍摄时间不同：是连拍，算「相似」不算「不同版本」
        var g = Assert.Single(DuplicateFinder.Find([
            C(1, 0, A) with { Sharpness = 100 },
            C(2, 1, A ^ 0b11) with { Sharpness = 300 },
            C(3, 2, A ^ 0b1100) with { Sharpness = null },
        ]));
        Assert.Equal(DuplicateKind.Similar, g.Kind);
        Assert.Equal("2,1,3", Ids(g));

        var s = Single(DuplicateFinder.Find([
            C(1, 0, A) with { Sharpness = 100 },
            C(2, 1, Near(A, 10)) with { Sharpness = 300 },
            C(3, 2, Near(A, 16)) with { Sharpness = null },
        ]), DuplicateKind.Similar);
        Assert.Equal("2,1,3", Ids(s));

        var t = Single(DuplicateFinder.Find([
            C(1, 0, A),
            C(2, 1, Near(A, 10)) with { AlbumCount = 1 },
            C(3, 2, Near(A, 16)),
        ]), DuplicateKind.Similar);
        Assert.Equal("2,1,3", Ids(t));
    }

    // ---------------- 优先级、忽略、顺序 ----------------

    [Fact]
    public void EachPhotoInOneGroup_RepresentativesCarryOver()
    {
        byte[] fp = [5];
        var gs = DuplicateFinder.Find([
            C(1, 0, A) with { ContentFingerprint = fp, FileSize = 77 },
            C(2, 0, A) with { ContentFingerprint = fp, FileSize = 77, RelativePath = @"备份\很长的路径\IMG_0001.JPG" },
            C(3, 9999, A) with { TakenAtSource = TakenAtSource.FileModified, Width = 1008, Height = 756 },     // 1 的缩小版
            C(4, 30, Near(A, 10)),                                  // 1 的相似
        ]);
        Assert.Equal([DuplicateKind.Identical, DuplicateKind.Version, DuplicateKind.Similar], gs.Select(g => g.Kind));
        Assert.Equal("1,2", Ids(gs[0]));
        Assert.Equal("1,3", Ids(gs[1]));   // 「完全相同」的代表 1 去参加「不同版本」，2 不再出现
        Assert.Equal("1,4", string.Join(",", gs[2].Members.Select(m => m.Id).Order()));   // 「不同版本」的代表 1 再去参加「相似」
        // 除了代表，每张照片只在一个组里
        var nonReps = gs.SelectMany(g => g.Members.Skip(1)).Select(m => m.Id).ToList();
        Assert.Equal(nonReps.Count, nonReps.Distinct().Count());
    }

    [Fact]
    public void RepresentativeJoinsSimilar()
    {
        var gs = DuplicateFinder.Find([
            C(1, 0, A),
            C(2, 9999, A) with { TakenAtSource = TakenAtSource.FileModified, Width = 1008, Height = 756 },
            C(3, 20, Near(A, 10)),
        ]);
        Assert.Equal("1,2", Ids(Single(gs, DuplicateKind.Version)));
        Assert.Equal("1,3", string.Join(",", Single(gs, DuplicateKind.Similar).Members.Select(m => m.Id).Order()));
    }

    [Fact]
    public void IgnoredPairs_AreNotLinked()
    {
        var list = new[] { C(1, 0, A), C(2, 1, A) };
        Assert.Single(DuplicateFinder.Find(list));
        Assert.Empty(DuplicateFinder.Find(list, new HashSet<(long, long)> { (1, 2) }));
    }

    [Fact]
    public void Groups_OrderedByKindThenNewestFirst()
    {
        var gs = DuplicateFinder.Find([
            C(1, 0, A), C(2, 1, Near(A, 10)),                 // 相似，早
            C(3, 3600, B), C(4, 3601, Near(B, 10)),           // 相似，晚
            C(5, 0) with { ContentFingerprint = [1], FileSize = 5 },
            C(6, 0) with { ContentFingerprint = [1], FileSize = 5 },
        ]);
        Assert.Equal([DuplicateKind.Identical, DuplicateKind.Similar, DuplicateKind.Similar], gs.Select(g => g.Kind));
        Assert.Equal(3, gs[1].Members.Min(m => m.Id));
    }

    // ---------------- 推荐保留 ----------------

    [Fact]
    public void Keep_EditedThenFavorite()
    {
        var g = KeepAdvisor.Build(DuplicateKind.Identical, [C(1), C(2) with { IsFavorite = true }, C(3) with { IsEdited = true }]);
        Assert.Equal("3,2,1", Ids(g));
        Assert.Equal(new HashSet<long> { 3 }, g.KeepIds);
        Assert.Equal(new HashSet<long> { 1, 2 }, g.DefaultCheckedIds);
    }

    [Fact]
    public void Keep_TwoEdited_BothKeptNothingCheckedAmongThem()
    {
        var g = KeepAdvisor.Build(DuplicateKind.Identical, [C(1) with { IsEdited = true }, C(2), C(3) with { IsEdited = true }]);
        Assert.Equal(new HashSet<long> { 1, 3 }, g.KeepIds);
        Assert.Equal(new HashSet<long> { 2 }, g.DefaultCheckedIds);
    }

    [Fact]
    public void Keep_Identical_AlbumThenImportFolderThenShorterPathThenOlder()
    {
        var inAlbum = C(1, rel: @"a\b\c\IMG.JPG") with { AlbumCount = 2 };
        var imported = C(2, rel: @"Imported\2026\05\IMG.JPG") with { FolderPath = @"C:\Users\me\Pictures\SmartPhoto" };
        var shortPath = C(3, rel: "IMG.JPG");
        var older = C(4, rel: "IMG.JPG") with { IndexedAtTicks = -5 };
        const string root = @"C:\Users\me\Pictures\SmartPhoto\";
        Assert.Equal("1,2,4,3", Ids(KeepAdvisor.Build(DuplicateKind.Identical, [shortPath, older, imported, inAlbum], root)));
        Assert.Equal("4,3,2", Ids(KeepAdvisor.Build(DuplicateKind.Identical, [shortPath, older, imported], null)));
        // 根文件夹名字是别的文件夹的前缀时不算在里面
        var lookalike = C(5, rel: "IMG.JPG") with { FolderPath = @"C:\Users\me\Pictures\SmartPhotoOld" };
        Assert.Equal("3,5", Ids(KeepAdvisor.Build(DuplicateKind.Identical, [lookalike, shortPath], root)));
    }

    [Theory]
    [InlineData(DuplicateKind.Version)]
    [InlineData(DuplicateKind.Similar)]
    public void Keep_OnlyIdenticalIsCheckedByDefault(DuplicateKind kind)
    {
        var g = KeepAdvisor.Build(kind, [C(1), C(2) with { Width = 1008, Height = 756 }, C(3) with { Format = "png" }]);
        Assert.Equal(new HashSet<long> { 1 }, g.KeepIds);
        Assert.Empty(g.DefaultCheckedIds);
        Assert.Equal(g.Members.Skip(1).Sum(m => m.FileSize), g.RemovableBytes);   // 「可释放」还是按不保留的算
    }

    [Fact]
    public void Keep_NeedsTwoMembers()
    {
        Assert.Throws<ArgumentException>(() => KeepAdvisor.Build(DuplicateKind.Similar, [C(1)]));
    }
}
