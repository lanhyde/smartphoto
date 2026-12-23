using System.Text;
using SmartPhoto.Core;
using SmartPhoto.Core.Duplicates;
using SmartPhoto.Core.Faces;
using SmartPhoto.Core.Memories;
using SmartPhoto.Core.Music;
using SmartPhoto.Core.Storage;
using SmartPhoto.Tests.Support;

namespace SmartPhoto.Tests;

/// <summary>后台算回忆（docs/design/memories.md 第 6 节，第 4 步）：找、精选、存、补算清晰度、用户的改动。</summary>
public sealed class MemoryAnalyzerTests : IDisposable
{
    private readonly TempDir _dir = new();
    private readonly LibraryDatabase _db;
    private readonly long _folder;
    private readonly FakeHasher _hasher = new();
    private static readonly DateTime s_mtime = new(2026, 5, 1, 0, 0, 0, DateTimeKind.Utc);
    private static readonly DateTime s_day = new(2025, 3, 10, 10, 0, 0);
    private static readonly DateTime s_today = new(2026, 12, 2);

    public MemoryAnalyzerTests()
    {
        _db = new LibraryDatabase(_dir.File("library.db"));
        _folder = _db.AddFolder(_dir.File("lib")).Id;
    }

    public void Dispose() => _dir.Dispose();

    /// <summary>一天里每 2 分钟一张，共 <paramref name="count"/> 张（一个「事件」）；文件大小各不相同（假的清晰度按大小）。</summary>
    private List<long> AddDay(int count, TakenAtSource source = TakenAtSource.ExifOriginal)
    {
        var records = new List<PhotoFileRecord>();
        for (int i = 0; i < count; i++)
        {
            var name = $"IMG_{i:D4}.jpg";
            var bytes = Encoding.UTF8.GetBytes(new string('x', 10 + i));
            _dir.Write(@"lib\" + name, bytes);
            records.Add(new PhotoFileRecord(_folder, name, bytes.Length, s_mtime, "jpg",
                new PhotoMetadata { TakenAt = s_day.AddMinutes(2 * i), TakenAtSource = source, Width = 4000, Height = 3000 }, 1));
        }
        _db.UpsertPhotos(records);
        return _db.GetDuplicateCandidates().OrderBy(c => c.TakenAt).Select(c => c.Id).ToList();
    }

    private static MusicTrack Track(string id, MusicMood mood) => new()
    {
        Id = id, Title = id, Artist = "Kevin MacLeod", Mood = mood, File = id + ".m4a", Bpm = 120, DurationSec = 200,
        FirstBeatSec = 0, Source = "https://incompetech.com/", License = "CC BY 4.0",
        LicenseUrl = "https://creativecommons.org/licenses/by/4.0/", Credit = id,
    };

    private MemoryAnalyzer Analyzer(IImageHasher? hasher = null) => new(_db, hasher ?? _hasher, () => null)
    {
        Today = () => s_today,
        Tracks = () => [Track("c1", MusicMood.Cheerful), Track("calm1", MusicMood.Calm)],
    };

    private static async Task RunAsync(MemoryAnalyzer a)
    {
        a.Request();
        await a.WhenIdleAsync().WaitAsync(TimeSpan.FromSeconds(20));
    }

    [Fact]
    public async Task Run_FindsCuratesStoresAndBackfillsSharpness()
    {
        var ids = AddDay(60);
        await using var a = Analyzer();
        int changed = 0;
        a.MemoriesChanged += (_, _) => Interlocked.Increment(ref changed);
        await RunAsync(a);

        Assert.Null(a.Status.LastError);
        var m = Assert.Single(a.Memories);
        Assert.Equal(MemoryKind.Event, m.Kind);
        Assert.Equal(60, m.Candidates);
        Assert.Equal(MusicMood.Cheerful, m.Mood);              // 白天的事件
        Assert.Equal("c1", m.Track);
        // 120 BPM、每张 1 小节（2 秒）：90 秒里最多 43 张（在乐句边界结束）；糊的（下四分位）先去掉
        Assert.Equal(43, MusicFitter.MaxPhotos(Track("c1", MusicMood.Cheerful)));
        Assert.InRange(m.PhotoIds.Count, MemoryCurator.MinPhotos(MemoryKind.Event), 43);
        Assert.All(m.PhotoIds, id => Assert.Contains(id, ids));
        Assert.Equal(m.PhotoIds.Order(), m.PhotoIds);          // 按时间
        Assert.Contains(m.CoverId!.Value, m.PhotoIds);
        Assert.Equal(60, _hasher.SharpnessCalls);              // 候选都补算了清晰度
        Assert.DoesNotContain(ids.Take(9), m.PhotoIds.Contains);    // 最小的 9 个文件（这个回忆里最后 15%、又低于全库下四分位）是「糊」的
        Assert.Equal(1, a.Status.Count);
        Assert.True(changed >= 2);                             // 读缓存一次、算完至少一次

        var stored = Assert.Single(_db.GetMemories());
        Assert.Equal(m with { PhotoIds = [], CandidateIds = [] }, stored with { PhotoIds = [], CandidateIds = [] });
        Assert.Equal(ids, stored.CandidateIds);                // 全部候选，按时间（「看全部照片」用）
        Assert.Equal(m.PhotoIds, stored.PhotoIds);

        // 再跑一轮：输入没变，不重算清晰度，结果原样（连计算时间都不变）
        _hasher.Reset();
        await RunAsync(a);
        Assert.Equal(0, _hasher.SharpnessCalls);
        Assert.Equal(stored.ComputedAtUtc, Assert.Single(_db.GetMemories()).ComputedAtUtc);
    }

    [Fact]
    public async Task NewAnalyzer_ShowsCachedMemoriesFirst()
    {
        AddDay(30);
        await using (var a = Analyzer()) await RunAsync(a);

        await using var b = Analyzer();
        var first = new TaskCompletionSource<IReadOnlyList<StoredMemory>>();
        b.MemoriesChanged += (_, _) => first.TrySetResult(b.Memories);
        b.IsPaused = () => true;                               // 计算被挡住，缓存照样先出来
        b.Request();
        var cached = await first.Task.WaitAsync(TimeSpan.FromSeconds(10));
        Assert.Single(cached);
        for (int i = 0; i < 100 && b.Status.Phase != MemoryAnalysisPhase.Waiting; i++) await Task.Delay(20);
        Assert.Equal(MemoryAnalysisPhase.Waiting, b.Status.Phase);
    }

    [Fact]
    public async Task UserChanges_HiddenMoodAndRemovedPhoto_SurviveRecompute()
    {
        AddDay(40);
        await using var a = Analyzer();
        await RunAsync(a);
        var m = Assert.Single(a.Memories);

        a.SetHidden(m.Id, true);
        Assert.True(a.Memories.Single().Hidden);

        long drop = m.PhotoIds[3];
        a.RemovePhoto(m.Id, drop);
        Assert.DoesNotContain(drop, a.Memories.Single().PhotoIds);   // 马上拿掉
        a.SetUserMood(m.Id, MusicMood.Calm);
        await a.WhenIdleAsync().WaitAsync(TimeSpan.FromSeconds(20));
        await RunAsync(a);

        var after = Assert.Single(_db.GetMemories());
        Assert.True(after.Hidden);
        Assert.Equal(MusicMood.Calm, after.UserMood);
        Assert.Equal(MusicMood.Calm, after.Mood);
        Assert.Equal("calm1", after.Track);
        Assert.DoesNotContain(drop, after.PhotoIds);
        Assert.Equal(0, a.Status.Count);                       // 藏起来的不算

        a.SetHidden(m.Id, false);
        a.SetUserMood(m.Id, null);
        await a.WhenIdleAsync().WaitAsync(TimeSpan.FromSeconds(20));
        await RunAsync(a);
        var restored = Assert.Single(_db.GetMemories());
        Assert.False(restored.Hidden);
        Assert.Equal("c1", restored.Track);
        Assert.DoesNotContain(drop, restored.PhotoIds);        // 「不要这张」一直记着
    }

    [Fact]
    public async Task TooFewLeftAfterRemoving_MemoryDisappears()
    {
        AddDay(15);                                            // 刚够一个事件；不到 20 张，不按清晰度去掉
        await using var a = Analyzer();
        await RunAsync(a);
        var m = Assert.Single(a.Memories);
        Assert.Equal(15, m.PhotoIds.Count);

        foreach (var id in m.PhotoIds.Take(6)) a.RemovePhoto(m.Id, id);
        await a.WhenIdleAsync().WaitAsync(TimeSpan.FromSeconds(20));
        await RunAsync(a);
        Assert.Empty(a.Memories);                              // 剩 9 张，不到 10 张
        Assert.Empty(_db.GetMemories());
    }

    [Fact]
    public async Task Forget_DropsPhotosAtOnce()
    {
        AddDay(30);
        await using var a = Analyzer();
        await RunAsync(a);
        var m = Assert.Single(a.Memories);
        var gone = new[] { m.PhotoIds[0], m.CoverId!.Value };

        _db.DeletePhotoRecordsSecurely(gone);
        a.Forget(gone);
        var now = Assert.Single(a.Memories);
        Assert.DoesNotContain(now.PhotoIds, gone.Contains);
        Assert.DoesNotContain(now.CoverId!.Value, gone);

        await a.WhenIdleAsync().WaitAsync(TimeSpan.FromSeconds(20));
        Assert.DoesNotContain(Assert.Single(_db.GetMemories()).PhotoIds, gone.Contains);
    }

    [Fact]
    public async Task FileTimesOnly_NoMemories()
    {
        AddDay(40, TakenAtSource.FileModified);               // 拷贝过来的文件：修改时间不可信
        await using var a = Analyzer();
        await RunAsync(a);
        Assert.Empty(a.Memories);
        Assert.Equal(0, _hasher.SharpnessCalls);
    }

    [Fact]
    public async Task NoHasher_NoTracks_StillWorks()
    {
        AddDay(40);
        await using var a = new MemoryAnalyzer(_db, null, () => null) { Today = () => s_today };
        await RunAsync(a);
        var m = Assert.Single(a.Memories);
        Assert.Null(m.Track);
        Assert.InRange(m.PhotoIds.Count, 10, 29);              // 固定 3 秒一张，90 秒里 29 张
    }

    /// <summary>加一段视频（MOV）：<paramref name="at"/> 拍的、<paramref name="sec"/> 秒长。</summary>
    private long AddVideo(string name, DateTime at, double sec, TakenAtSource source = TakenAtSource.ExifOriginal)
    {
        var bytes = Encoding.UTF8.GetBytes("video " + name);
        _dir.Write(@"lib\" + name, bytes);
        var before = _db.GetDuplicateCandidates().Select(c => c.Id).ToHashSet();
        _db.UpsertPhotos([new PhotoFileRecord(_folder, name, bytes.Length, s_mtime, "mov",
            new PhotoMetadata { TakenAt = at, TakenAtSource = source, Width = 1920, Height = 1080, DurationMs = (int)(sec * 1000) }, 1)]);
        _db.RefreshCompanions();                               // 短的 MOV 入库时先当实况藏起来，扫描完再算准（扫描就是这样）
        return _db.GetDuplicateCandidates().Single(c => !before.Contains(c.Id)).Id;
    }

    [Fact]
    public async Task Videos_InTheMemoryTime_BecomeClips()
    {
        var photos = AddDay(60);                               // 10:00–11:58
        long v20 = AddVideo("V20.mov", s_day.AddMinutes(15), 20);
        long v30 = AddVideo("V30.mov", s_day.AddMinutes(61), 30);
        long v12 = AddVideo("V12.mov", s_day.AddMinutes(110), 12);
        long tiny = AddVideo("TINY.mov", s_day.AddMinutes(50), 1);   // 不够 1 个位置
        long late = AddVideo("LATE.mov", s_day.AddMinutes(200), 30); // 回忆的时间以外
        long noTime = AddVideo("NOTIME.mov", s_day.AddMinutes(30), 30, TakenAtSource.FileModified);
        await using var a = Analyzer();
        await RunAsync(a);

        Assert.Null(a.Status.LastError);
        var m = Assert.Single(a.Memories);
        Assert.Equal(60, m.Candidates);                        // 照片的候选数不变（回忆页的排序）
        // 120 BPM：43 个位置，片段预算 10 → 最多 5 段；3 段视频够长，都占 2 个位置
        Assert.Equal([v20, v30, v12], m.PhotoIds.Where(id => !photos.Contains(id)));
        Assert.Equal(43 - 6, m.PhotoIds.Count(photos.Contains));
        var at = _db.GetDuplicateCandidates().ToDictionary(c => c.Id, c => c.TakenAt);
        Assert.Equal(m.PhotoIds.OrderBy(id => at[id]), m.PhotoIds);   // 照片和片段按时间
        Assert.Contains(m.CoverId!.Value, photos);             // 封面还是照片
        // 「看全部照片」：回忆时间里的视频都在候选里（太短的也在），按时间
        var stored = Assert.Single(_db.GetMemories());
        Assert.Equal(photos.Concat([v20, v30, v12, tiny]).OrderBy(id => at[id]), stored.CandidateIds);
        Assert.DoesNotContain(late, stored.CandidateIds);
        Assert.DoesNotContain(noTime, stored.CandidateIds);

        // 「不要这张」去掉一段视频：重新挑，只剩 2 段，空出的位置给照片
        a.RemovePhoto(m.Id, v30);
        await a.WhenIdleAsync().WaitAsync(TimeSpan.FromSeconds(20));
        await RunAsync(a);
        var after = Assert.Single(a.Memories);
        Assert.Equal([v20, v12], after.PhotoIds.Where(id => !photos.Contains(id)));
        Assert.Equal(43 - 4, after.PhotoIds.Count(photos.Contains));
        Assert.Contains(v30, after.CandidateIds);              // 候选里还在
    }

    [Fact]
    public async Task NoVideos_SameHashAsBefore()
    {
        AddDay(40);
        await using var a = Analyzer();
        await RunAsync(a);
        var before = Assert.Single(_db.GetMemories());
        // 回忆时间以外加一段视频：这个回忆的输入没变，不重新精选
        AddVideo("LATE.mov", s_day.AddDays(1), 30);
        await RunAsync(a);
        var after = Assert.Single(_db.GetMemories());
        Assert.Equal(before.InputHash, after.InputHash);
        Assert.Equal(before.ComputedAtUtc, after.ComputedAtUtc);
    }

    /// <summary>记下一段视频看过的结果（<see cref="AddVideo"/> 加的：大小、修改时间按那里的算）。</summary>
    private void SaveFrames(long id, string name, byte[]? seconds, int version = ClipQuality.Version) =>
        Assert.True(_db.SaveClipFrames(id, Encoding.UTF8.GetByteCount("video " + name), s_mtime.Ticks, version, true, seconds, DateTime.UtcNow));

    private static byte[] Seconds(int count, int badFrom, int badTo)
    {
        var s = new byte[count];
        for (int i = badFrom; i < badTo; i++) s[i] = (byte)ClipSecond.Misshot;
        return s;
    }

    [Fact]
    public async Task ClipFrames_BadVideosAreNotPicked_AndAnalysisRepicks()
    {
        var photos = AddDay(60);
        long v20 = AddVideo("V20.mov", s_day.AddMinutes(15), 20);
        long v30 = AddVideo("V30.mov", s_day.AddMinutes(61), 30);
        long v12 = AddVideo("V12.mov", s_day.AddMinutes(110), 12);
        await using var a = Analyzer();
        await RunAsync(a);
        Assert.Equal([v20, v30, v12], Assert.Single(a.Memories).PhotoIds.Where(id => !photos.Contains(id)));
        var before = Assert.Single(_db.GetMemories());

        // 看完：V20 整段对着裤腿（不当片段）；V30 前 20 秒是脚（67%，还能用）；V12 读不出来（不当片段）
        SaveFrames(v20, "V20.mov", Seconds(20, 0, 20));
        SaveFrames(v30, "V30.mov", Seconds(30, 0, 20));
        SaveFrames(v12, "V12.mov", null);
        await RunAsync(a);
        var m = Assert.Single(a.Memories);
        Assert.Equal([v30], m.PhotoIds.Where(id => !photos.Contains(id)));
        Assert.NotEqual(before.InputHash, Assert.Single(_db.GetMemories()).InputHash);   // 看完的结果变了：重新挑
        Assert.Contains(v20, m.CandidateIds);                  // 「看全部照片」里还在

        // 规则换了版本：旧的结果不算，照旧按整段的时长
        SaveFrames(v20, "V20.mov", Seconds(20, 0, 20), version: ClipQuality.Version - 1);
        await RunAsync(a);
        Assert.Contains(v20, Assert.Single(a.Memories).PhotoIds);
    }

    /// <summary>
    /// 假的取帧：按文件名决定每秒的画面。<see cref="Script"/>：文件名 → 第几秒 → 'o' 正常、'd' 全黑、'f' 脚（假模型认成误拍）；
    /// 文件名里有 "BAD" 解不了，有 "LOCK" 读不了。
    /// </summary>
    private sealed class FakeClipReader : IClipFrameReader
    {
        public readonly Dictionary<string, string> Script = new(StringComparer.OrdinalIgnoreCase);
        public readonly List<string> Calls = [];

        public Task ReadAsync(string path, IReadOnlyList<double> timesSec, Action<int, BgraImage> onFrame, CancellationToken ct)
        {
            var name = Path.GetFileName(path);
            lock (Calls) Calls.Add(name);
            if (name.Contains("BAD")) throw new InvalidDataException("解不了");
            if (name.Contains("LOCK")) throw new IOException("被占用");
            var script = Script.GetValueOrDefault(name, "");
            for (int i = 0; i < timesSec.Count; i++)
            {
                int sec = (int)timesSec[i];
                char c = sec < script.Length ? script[sec] : 'o';
                var px = new byte[4 * 4 * 4];
                if (c != 'd') Array.Fill(px, (byte)200);
                if (c == 'f') px[0] = 1;
                onFrame(i, new BgraImage(px, 4, 4));
            }
            return Task.CompletedTask;
        }
    }

    private sealed class FakeClipModel : IClipMisshotModel
    {
        public bool Disposed;
        public double MisshotProbability(BgraImage frame) => frame.Pixels[0] == 1 ? 0.9 : 0.1;
        public void Dispose() => Disposed = true;
    }

    [Fact]
    public async Task ClipScan_InTheBackground_DropsBadVideosAndRepicks()
    {
        var photos = AddDay(60);
        long v20 = AddVideo("V20.mov", s_day.AddMinutes(15), 20);
        long v30 = AddVideo("V30.mov", s_day.AddMinutes(61), 30);
        long v12 = AddVideo("V12_BAD.mov", s_day.AddMinutes(110), 12);
        long locked = AddVideo("LOCK.mov", s_day.AddMinutes(80), 12);
        long late = AddVideo("LATE.mov", s_day.AddMinutes(200), 30);   // 回忆的时间以外：不看
        var reader = new FakeClipReader();
        reader.Script["V20.mov"] = new string('f', 20);                 // 整段对着脚
        reader.Script["V30.mov"] = "oooooooo" + new string('d', 8);     // 8–15 秒全黑：1/3 处（10 秒）不能用
        int loads = 0;
        await using var a = Analyzer();
        a.ClipFrames = reader;
        a.ClipModelAvailable = () => true;
        a.CreateClipModel = () => { loads++; return new FakeClipModel(); };
        await RunAsync(a);

        Assert.Null(a.Status.LastError);
        Assert.Equal(1, loads);                                         // 一轮加载一次
        Assert.DoesNotContain("LATE.mov", reader.Calls);
        var frames = _db.GetClipFrames();
        Assert.Equal(new[] { v20, v30, v12 }.Order(), frames.Keys.Order());
        Assert.False(frames.ContainsKey(locked));                       // 读不了：这次不存，下次启动再试
        Assert.Null(frames[v12].Seconds);                               // 解不了：记成看不了
        Assert.True(frames[v20].WithModel);
        Assert.All(frames[v20].Seconds!, b => Assert.Equal((byte)ClipSecond.Misshot, b));

        var m = Assert.Single(a.Memories);
        var clips = m.PhotoIds.Where(id => !photos.Contains(id)).ToList();
        Assert.DoesNotContain(v20, clips);
        Assert.DoesNotContain(v12, clips);
        Assert.Contains(v30, clips);
        // 放映、导出：V30 从全黑的后面开始
        var map = ClipQualityMap.Load(_db);
        Assert.Equal(16.0, map.StartSec(v30, 30, 6.45), 6);
        Assert.Equal(14.0, map.UsableSec(v30, 30), 6);

        // 再来一轮：看过的不重看，读不了的这次运行里也不再试
        reader.Calls.Clear();
        await RunAsync(a);
        Assert.Empty(reader.Calls);
    }

    [Fact]
    public async Task ClipScan_WithoutModel_OnlyDark_ThenRescansWhenModelArrives()
    {
        AddDay(60);
        long v20 = AddVideo("V20.mov", s_day.AddMinutes(15), 20);
        var reader = new FakeClipReader();
        reader.Script["V20.mov"] = new string('f', 20);
        bool model = false;
        await using var a = Analyzer();
        a.ClipFrames = reader;
        a.ClipModelAvailable = () => model;
        a.CreateClipModel = () => new FakeClipModel();
        await RunAsync(a);
        var row = _db.GetClipFrames()[v20];
        Assert.False(row.WithModel);
        Assert.All(row.Seconds!, b => Assert.Equal((byte)ClipSecond.Ok, b));   // 没模型认不出脚
        Assert.Contains(v20, Assert.Single(a.Memories).PhotoIds);

        // 模型有了：重看，这次整段不能用
        model = true;
        reader.Calls.Clear();
        await RunAsync(a);
        Assert.Equal(["V20.mov"], reader.Calls);
        Assert.True(_db.GetClipFrames()[v20].WithModel);
        Assert.DoesNotContain(v20, Assert.Single(a.Memories).PhotoIds);
    }

    [Fact]
    public async Task ClipScan_ModelFailsToLoad_DarkOnly_NoEndlessRescans()
    {
        AddDay(60);
        long v20 = AddVideo("V20.mov", s_day.AddMinutes(15), 20);
        var reader = new FakeClipReader();
        int loads = 0;
        await using var a = Analyzer();
        a.ClipFrames = reader;
        a.ClipModelAvailable = () => true;
        a.CreateClipModel = () => { loads++; throw new InvalidOperationException("模型坏了"); };
        await RunAsync(a);
        Assert.False(_db.GetClipFrames()[v20].WithModel);
        reader.Calls.Clear();
        await RunAsync(a);
        Assert.Empty(reader.Calls);                                     // 这次运行里不再试模型、不重看
        Assert.Equal(1, loads);
    }

    private sealed class FakeHasher : IImageHasher
    {
        public int SharpnessCalls;
        public void Reset() => SharpnessCalls = 0;

        public Task<PerceptualHashResult> HashThumbnailAsync(string thumbnailPath, CancellationToken ct) =>
            throw new NotSupportedException();

        public Task<double> MeasureSharpnessAsync(string originalPath, CancellationToken ct)
        {
            Interlocked.Increment(ref SharpnessCalls);
            return Task.FromResult((double)new FileInfo(originalPath).Length);
        }
    }
}
