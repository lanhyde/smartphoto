using System.Text;
using SmartPhoto.Core;
using SmartPhoto.Core.Duplicates;
using SmartPhoto.Core.Editing;
using SmartPhoto.Core.Storage;
using SmartPhoto.Core.Thumbnails;
using SmartPhoto.Tests.Support;

namespace SmartPhoto.Tests;

/// <summary>
/// 后台重复分析（第 3 步）：补 pHash、快速指纹、清晰度、分组；生成缩略图时顺手算 pHash；
/// 写 pHash 时检查照片没变。解码用假的：缩略图文件里写原图路径，pHash 按文件名查表。
/// </summary>
public sealed class DuplicateAnalyzerTests : IDisposable
{
    private readonly TempDir _dir = new();
    private readonly LibraryDatabase _db;
    private readonly long _folder;
    private readonly FakeHasher _hasher = new();
    private static readonly DateTime s_mtime = new(2026, 5, 1, 0, 0, 0, DateTimeKind.Utc);
    private static readonly DateTime s_taken = new(2026, 5, 31, 14, 0, 0);

    public DuplicateAnalyzerTests()
    {
        _db = new LibraryDatabase(_dir.File("library.db"));
        _folder = _db.AddFolder(_dir.File("lib")).Id;
    }

    public void Dispose() => _dir.Dispose();

    /// <summary>在磁盘上写一个文件并入库（大小就是内容长度），返回 id。</summary>
    private long Add(string name, string content, double seconds = 0, ulong hash = 0, TakenAtSource source = TakenAtSource.ExifOriginal)
    {
        var bytes = Encoding.UTF8.GetBytes(content);
        _dir.Write(@"lib\" + name, bytes);
        _db.UpsertPhotos([new PhotoFileRecord(_folder, name, bytes.Length, s_mtime, "jpg",
            new PhotoMetadata { TakenAt = s_taken.AddSeconds(seconds), TakenAtSource = source, Width = 40, Height = 30 }, 1)]);
        _hasher.Hashes[name] = hash;
        return _db.GetDuplicateCandidates().Single(c => c.RelativePath == name).Id;
    }

    private void MarkThumbnailsReady() =>
        _db.SetThumbnailStates(_db.GetDuplicateCandidates().Select(c => (c.Id, ThumbnailState.Ready)).ToList());

    private ThumbnailService Thumbs(IImageHasher? hasher = null) =>
        new(_db, new FakeEncoder(), _dir.File("thumbs"), workerCount: 1, hasher: hasher);

    private static async Task RunAsync(DuplicateAnalyzer a)
    {
        a.Request();
        await a.WhenIdleAsync().WaitAsync(TimeSpan.FromSeconds(20));
    }

    [Fact]
    public async Task Analyzer_HashesFingerprintsAndGroups()
    {
        long a = Add("a.jpg", "same bytes", 0, 0x0F0F_0F0F_0F0F_0F0FUL);
        long copy = Add("备份_a.jpg", "same bytes", 0, 0x0F0F_0F0F_0F0F_0F0FUL);
        long b = Add("b.jpg", "other", 3600, 0xF0F0_0000_FFFF_1234UL);
        // 连拍：2 秒、距离 10 → 相似
        long s1 = Add("s1.jpg", "burst one!!!", 7200, 0x1111_2222_3333_4444UL);
        long s2 = Add("s2.jpg", "burst two!!!!", 7202, 0x1111_2222_3333_4444UL ^ 0x3FF);
        MarkThumbnailsReady();

        await using var thumbs = Thumbs();
        await using var analyzer = new DuplicateAnalyzer(_db, thumbs, _hasher);
        var changed = 0;
        analyzer.GroupsChanged += (_, _) => Interlocked.Increment(ref changed);
        await RunAsync(analyzer);

        var stats = _db.GetDuplicateAnalysisStats();
        Assert.Equal(5, stats.PhashReady);
        Assert.Equal(0, stats.PhashPending);
        Assert.Equal(2, stats.Fingerprints);          // 只有大小相同的 a 和备份_a
        Assert.Equal(2, stats.SharpnessScores);       // 只给相似组算
        Assert.Equal(1, changed);

        var groups = analyzer.Groups;
        var identical = Assert.Single(groups, g => g.Kind == DuplicateKind.Identical);
        Assert.Equal(new[] { a, copy }.Order(), identical.Members.Select(m => m.Id).Order());
        var similar = Assert.Single(groups, g => g.Kind == DuplicateKind.Similar);
        Assert.Equal(s2, similar.Members[0].Id);      // 假的清晰度按文件大小：s2 更「清晰」
        Assert.DoesNotContain(groups, g => g.Members.Any(m => m.Id == b));

        var status = analyzer.Status;
        Assert.Equal(DuplicateAnalysisPhase.Idle, status.Phase);
        Assert.Equal(new DuplicateSummary(1, 0, 1, "same bytes".Length), status.Summary);

        // 再跑一轮：什么都不用重算
        _hasher.Reset();
        await RunAsync(analyzer);
        Assert.Equal(0, _hasher.ThumbnailCalls);
        Assert.Equal(0, _hasher.SharpnessCalls);
    }

    [Fact]
    public async Task Analyzer_Forget_DropsGroupsAtOnce()
    {
        long a = Add("a.jpg", "same bytes", 0, 0x0F0F_0F0F_0F0F_0F0FUL);
        Add("备份_a.jpg", "same bytes", 0, 0x0F0F_0F0F_0F0F_0F0FUL);
        Add("s1.jpg", "burst one!!!", 7200, 0x1111_2222_3333_4444UL);
        Add("s2.jpg", "burst two!!!!", 7202, 0x1111_2222_3333_4444UL ^ 0x3FF);
        MarkThumbnailsReady();
        await using var thumbs = Thumbs();
        await using var analyzer = new DuplicateAnalyzer(_db, thumbs, _hasher);
        await RunAsync(analyzer);
        Assert.Equal(2, analyzer.Groups.Count);

        // a 移进了私密相册：记录删掉，内存里的组马上去掉（不等下一轮），数字跟着变
        _db.DeletePhotoRecordsSecurely([a]);
        var changed = 0;
        analyzer.GroupsChanged += (_, _) => Interlocked.Increment(ref changed);
        analyzer.Forget([a]);
        Assert.DoesNotContain(analyzer.Groups, g => g.Members.Any(m => m.Id == a));
        Assert.Equal(0, analyzer.Status.Summary.IdenticalGroups);
        Assert.True(changed >= 1);

        await analyzer.WhenIdleAsync().WaitAsync(TimeSpan.FromSeconds(20));   // Forget 也要求重新分析：结果一样
        Assert.Equal(DuplicateKind.Similar, Assert.Single(analyzer.Groups).Kind);
    }

    [Fact]
    public async Task Analyzer_WaitsWhilePaused()
    {
        Add("a.jpg", "x", hash: 1);
        MarkThumbnailsReady();
        await using var thumbs = Thumbs();
        await using var analyzer = new DuplicateAnalyzer(_db, thumbs, _hasher);
        bool paused = true;
        analyzer.IsPaused = () => paused;
        analyzer.Request();
        // 等它进入「等待」（不用固定时间：机器忙时 300 毫秒可能还没走到那一步），再多等一会儿确认它真的停着
        var deadline = DateTime.UtcNow.AddSeconds(10);
        while (analyzer.Status.Phase != DuplicateAnalysisPhase.Waiting && DateTime.UtcNow < deadline) await Task.Delay(20);
        Assert.Equal(DuplicateAnalysisPhase.Waiting, analyzer.Status.Phase);
        await Task.Delay(200);
        Assert.Equal(DuplicateAnalysisPhase.Waiting, analyzer.Status.Phase);
        Assert.Equal(0, _hasher.ThumbnailCalls);

        paused = false;
        await analyzer.WhenIdleAsync().WaitAsync(TimeSpan.FromSeconds(20));
        Assert.Equal(1, _db.GetDuplicateAnalysisStats().PhashReady);
    }

    [Fact]
    public async Task Analyzer_UnreadableThumbnailIsFailed_NotRetriedForever()
    {
        Add("bad.jpg", "x", hash: 1);
        _hasher.Throw.Add("bad.jpg");
        MarkThumbnailsReady();
        await using var thumbs = Thumbs();
        await using var analyzer = new DuplicateAnalyzer(_db, thumbs, _hasher);
        await RunAsync(analyzer);
        var stats = _db.GetDuplicateAnalysisStats();
        Assert.Equal(1, stats.PhashFailed);
        Assert.Equal(0, stats.PhashPending);
    }

    [Fact]
    public async Task ThumbnailService_HashesWhatItGenerates()
    {
        long id = Add("a.jpg", "pixels", hash: 0xABCD);
        await using (var thumbs = Thumbs(_hasher))
        {
            var key = _db.GetPendingThumbnails(null, 10).Single().Key;
            Assert.NotNull(await thumbs.RequestAsync(key));
        }   // Dispose 时把状态写进数据库
        var c = _db.GetDuplicateCandidates().Single();
        Assert.Equal(PhashState.Ready, c.PhashState);
        Assert.Equal(0xABCDUL, c.Phash);
        Assert.Equal(1, _hasher.ThumbnailCalls);
    }

    [Fact]
    public void HashWrites_IgnoreStaleKeys()
    {
        long id = Add("a.jpg", "pixels", hash: 1);
        var key = new ThumbnailKey(id, "", "pixels".Length, s_mtime.Ticks);
        var h = new PerceptualHashResult(5, default, true);

        Assert.Equal(0, _db.SetPerceptualHashesForKeys([(key with { MTimeTicks = 1 }, PhashState.Ready, h)]));   // 文件变了
        Assert.Equal(0, _db.SetPerceptualHashesForKeys([(key with { RecipeHash = "r" }, PhashState.Ready, h)])); // 配方对不上
        Assert.Equal(1, _db.SetPerceptualHashesForKeys([(key, PhashState.Ready, h)]));

        var recipeHash = _db.SaveEdit(id, new EditRecipe { Geometry = new GeometrySettings { QuarterTurns = 1 } });
        Assert.Equal(0, _db.SetPerceptualHashesForKeys([(key, PhashState.Ready, h)]));                            // 编辑以后旧缩略图的哈希作废
        Assert.Equal(1, _db.SetPerceptualHashesForKeys([(key with { RecipeHash = recipeHash }, PhashState.Ready, h)]));
    }

    [Fact]
    public void PendingQueries_SkipVideosTrashAndUniqueSizes()
    {
        long a = Add("a.jpg", "12345", hash: 1);
        long b = Add("b.jpg", "abcde", hash: 2);     // 和 a 一样大
        long c = Add("c.jpg", "longer!", hash: 3);   // 大小唯一
        long d = Add("d.jpg", "zzzzz", hash: 4);     // 也一样大，但在最近删除里
        _db.TrashPhotos([d], DateTime.UtcNow);
        _db.UpsertPhotos([new PhotoFileRecord(_folder, "v.mov", 5, s_mtime, "mov",
            new PhotoMetadata { TakenAt = s_taken, TakenAtSource = TakenAtSource.VideoCreationDate, DurationMs = 60_000 }, 1)]);   // 普通视频（短的会被当成实况的视频藏起来）
        MarkThumbnailsReady();

        // pHash：照片都要算（不管大小），视频和最近删除里的不算
        Assert.Equal(new[] { a, b, c }.Order(), _db.GetPhashPending(null, 100).Select(p => p.Key.Id).Order());
        var fp = _db.GetFingerprintPending().Select(p => p.Id).ToList();
        Assert.Contains(a, fp);
        Assert.Contains(b, fp);
        Assert.DoesNotContain(c, fp);
        Assert.DoesNotContain(d, fp);
        Assert.Equal(3, fp.Count);   // 视频也算（大小 5）

        // 缩略图失败的不算「待算」（它们算不了 pHash）
        _db.SetThumbnailStates([(a, ThumbnailState.Failed)]);
        Assert.Equal(2, _db.GetDuplicateAnalysisStats().PhashPending);   // b 和 c（d 在最近删除里）
    }

    // ---------------- 假的解码 ----------------

    private sealed class FakeEncoder : IThumbnailEncoder
    {
        public Task<(int Width, int Height)> CreateThumbnailAsync(string sourcePath, string destinationPath, int targetShortSide,
            int maxLongSide, EditRecipe? recipe, string? liveVideoPath, CancellationToken ct)
        {
            File.WriteAllText(destinationPath, sourcePath);
            return Task.FromResult((40, 30));
        }
    }

    private sealed class FakeHasher : IImageHasher
    {
        public readonly Dictionary<string, ulong> Hashes = [];
        public readonly HashSet<string> Throw = [];
        public int ThumbnailCalls, SharpnessCalls;

        public void Reset() { ThumbnailCalls = 0; SharpnessCalls = 0; }

        public Task<PerceptualHashResult> HashThumbnailAsync(string thumbnailPath, CancellationToken ct)
        {
            Interlocked.Increment(ref ThumbnailCalls);
            var name = Path.GetFileName(File.ReadAllText(thumbnailPath));
            if (Throw.Contains(name)) throw new InvalidDataException("坏图");
            return Task.FromResult(new PerceptualHashResult(Hashes[name], default, true));
        }

        public Task<double> MeasureSharpnessAsync(string originalPath, CancellationToken ct)
        {
            Interlocked.Increment(ref SharpnessCalls);
            return Task.FromResult((double)new FileInfo(originalPath).Length);
        }
    }
}
