using Microsoft.Data.Sqlite;
using SmartPhoto.Core;
using SmartPhoto.Core.Editing;
using SmartPhoto.Core.Faces;
using SmartPhoto.Core.Scene;
using SmartPhoto.Core.Storage;
using SmartPhoto.Core.Thumbnails;
using SmartPhoto.Tests.Support;

namespace SmartPhoto.Tests;

/// <summary>
/// 场景 / 物体搜索的后台分析（docs/design/scene-search.md 第 2 步）：数据库 v17、SceneAnalyzer、隐私。
/// 用假的缩略图和假的编码器（文件内容就是「照片里有什么」），不用模型。
/// </summary>
public sealed class SceneAnalyzerTests : IDisposable
{
    private const int Dim = SceneModels.Dimensions;
    private readonly TempDir _dir = new();
    private readonly LibraryDatabase _db;
    private readonly long _folder;
    private readonly FakeSource _source = new();
    private static readonly DateTime s_mtime = new(2026, 5, 1, 0, 0, 0, DateTimeKind.Utc);
    private int? _modelVersion = 1;

    public SceneAnalyzerTests()
    {
        _db = new LibraryDatabase(_dir.File("library.db"));
        _folder = _db.AddFolder(_dir.File("lib")).Id;
    }

    public void Dispose() => _dir.Dispose();

    /// <summary>
    /// 写一个文件并入库，缩略图标成已生成（<paramref name="thumbReady"/> 为 false 时还没生成）。
    /// 内容的第一个字决定特征朝哪个方向（同一个字的照片特征相同）；"!io" 读不了，"!bad" 解不了，
    /// "!none" 缩略图生成不了，"!gpu" 显卡上出错。
    /// </summary>
    private long Add(string name, string content, int secondsAgo = 0, DateTime? mtime = null, bool thumbReady = true)
    {
        var path = _dir.Write(@"lib\" + name, System.Text.Encoding.UTF8.GetBytes(content));
        _db.UpsertPhotos([new PhotoFileRecord(_folder, name, new FileInfo(path).Length, mtime ?? s_mtime, "jpg",
            new PhotoMetadata { TakenAt = new DateTime(2026, 5, 31).AddSeconds(-secondsAgo), TakenAtSource = TakenAtSource.ExifOriginal }, 1)]);
        long id = _db.IdOfPath(path) ?? throw new InvalidOperationException(path);
        if (thumbReady) ThumbReady(id);
        return id;
    }

    private void ThumbReady(long id) => _db.SetThumbnailStates([(id, ThumbnailState.Ready)]);

    private static float[] VectorOf(string content)
    {
        var v = new float[Dim];
        v[content[0] % Dim] = 0.8f;
        v[(content[0] + 7) % Dim] = 0.6f;
        return v;
    }

    private sealed class FakeSource : ISceneImageSource
    {
        public readonly List<(string Name, string? Recipe)> Calls = [];
        public string LastContent = "";

        public Task<BgraImage?> LoadAsync(ThumbnailKey key, CancellationToken ct)
        {
            var text = File.ReadAllText(key.FullPath);
            if (text == "!io") throw new IOException("被占用");
            if (text == "!bad") throw new InvalidDataException("解不了");
            if (text == "!none") return Task.FromResult<BgraImage?>(null);
            lock (Calls) Calls.Add((Path.GetFileName(key.FullPath), key.RecipeHash));
            LastContent = text;
            return Task.FromResult<BgraImage?>(new BgraImage(new byte[4 * 4 * 4], 4, 4));
        }
    }

    private sealed class FakeEngine(FakeSource source, InferenceDevice device) : ISceneEngine
    {
        public InferenceDevice Device => device;
        public bool Disposed;

        public float[] Encode(BgraImage image)
        {
            if (Disposed) throw new ObjectDisposedException("engine");
            if (source.LastContent == "!gpu" && device == InferenceDevice.DirectML) throw new InvalidOperationException("设备丢失");
            return VectorOf(source.LastContent);
        }

        public void Dispose() => Disposed = true;
    }

    private readonly List<FakeEngine> _engines = [];

    private SceneAnalyzer Analyzer(Func<bool>? paused = null, bool failLoad = false) =>
        new(_db, _source, () => _modelVersion, gpu =>
        {
            if (failLoad) throw new SceneModelsUnavailableException("图片模型加载不了：坏了");
            var e = new FakeEngine(_source, gpu ? InferenceDevice.DirectML : InferenceDevice.Cpu);
            lock (_engines) _engines.Add(e);
            return e;
        }) { IsPaused = paused ?? (() => false) };

    private static async Task RunAsync(SceneAnalyzer a)
    {
        a.Request();
        await a.WhenIdleAsync().WaitAsync(TimeSpan.FromSeconds(20));
    }

    private long Scalar(string sql)
    {
        using var conn = new SqliteConnection($"Data Source={_db.DatabasePath}");
        conn.Open();
        using var cmd = conn.CreateCommand();
        cmd.CommandText = sql;
        return Convert.ToInt64(cmd.ExecuteScalar());
    }

    private string[] Names() => _source.Calls.Select(c => c.Name).ToArray();

    [Fact]
    public async Task AnalyzesPhotosWithThumbnails_NewestFirst()
    {
        long a1 = Add("old.jpg", "a", secondsAgo: 100);
        long b1 = Add("new.jpg", "b", secondsAgo: 0);
        long waiting = Add("nothumb.jpg", "c", thumbReady: false);
        long trashed = Add("trashed.jpg", "d", secondsAgo: 50);
        _db.TrashPhotos([trashed], DateTime.UtcNow);
        int changes = 0;
        await using var a = Analyzer();
        a.ResultsChanged += (_, _) => Interlocked.Increment(ref changes);
        await RunAsync(a);

        Assert.Equal(["new.jpg", "old.jpg"], Names());
        Assert.Equal(1, changes);
        Assert.Equal(InferenceDevice.DirectML, a.Status.Device);
        Assert.Equal(ScenePhase.Idle, a.Status.Phase);
        Assert.True(_engines.Single().Disposed);   // 做完一轮就释放
        var st = _db.GetSceneStats(1);
        Assert.Equal((3, 2, 0, 1), (st.Photos, st.Done, st.Failed, st.Pending));   // 最近删除的不算；没缩略图的等着

        var emb = _db.GetSceneEmbeddings(1).ToDictionary(e => e.PhotoId, e => e.Vector);
        Assert.Equal([a1, b1], emb.Keys.Order().ToArray());
        Assert.Equal(0.8f, emb[a1]['a' % Dim], 2);
        Assert.Empty(_db.GetSceneEmbeddings(2));

        // 缩略图补好了：再来一轮只做它
        ThumbReady(waiting);
        _source.Calls.Clear();
        await RunAsync(a);
        Assert.Equal(["nothumb.jpg"], Names());
    }

    [Fact]
    public async Task EmbeddingsFeedTheMatcher()
    {
        // 200 张以上用标准分：一张「x」在一堆各不相同的照片里
        // 特征的方向：第 i 张在第 2i、2i+7 维，「x」在第 500、507 维（不重叠）
        for (int i = 0; i < 220; i++) Add($"p{i}.jpg", ((char)(Dim * 40 + i * 2)).ToString(), secondsAgo: i);
        long x = Add("x.jpg", ((char)(Dim * 40 + 500)).ToString(), secondsAgo: 1000);
        await using var a = Analyzer();
        await RunAsync(a);
        var m = new SceneMatcher(_db.GetSceneEmbeddings(1));
        Assert.Equal(221, m.Count);
        Assert.Equal([x], m.Match(SceneVectors.Normalize(VectorOf(((char)(Dim * 40 + 500)).ToString()))).ToArray());
    }

    [Fact]
    public async Task EditedPhoto_AnalyzedAgainWithNewRecipe()
    {
        long id = Add("a.jpg", "a");
        await using var a = Analyzer();
        await RunAsync(a);
        Assert.Equal(("a.jpg", (string?)null), _source.Calls.Single());

        // 编辑：缩略图要重新生成，生成以前不重做；旧特征照常能搜
        var hash = _db.SaveEdit(id, new EditRecipe { Geometry = new GeometrySettings { QuarterTurns = 1 } });
        Assert.NotNull(hash);
        Assert.Empty(_db.GetScenePending(1, 10));
        Assert.Equal(1, _db.GetSceneStats(1).Pending);
        Assert.Single(_db.GetSceneEmbeddings(1));

        ThumbReady(id);
        Assert.Equal(hash, _db.GetScenePending(1, 10).Single().RecipeHash);
        _source.Calls.Clear();
        await RunAsync(a);
        Assert.Equal(("a.jpg", hash), _source.Calls.Single());
        Assert.Equal(1, _db.GetSceneStats(1).Done);

        // 复原：配方变回 NULL，也要重做
        _db.SaveEdit(id, new EditRecipe());
        ThumbReady(id);
        Assert.Null(_db.GetScenePending(1, 10).Single().RecipeHash);
    }

    [Fact]
    public void SaveIsDropped_WhenFileOrRecipeChangedDuringAnalysis()
    {
        long id = Add("a.jpg", "a");
        var key = _db.GetScenePending(1, 10).Single();
        _db.SaveEdit(id, new EditRecipe { Geometry = new GeometrySettings { QuarterTurns = 2 } });   // 分析途中编辑了
        Assert.False(_db.SaveSceneEmbedding(key, 1, SceneScanState.Done, VectorOf("a"), DateTime.UtcNow));

        long id2 = Add("b.jpg", "b");
        var key2 = _db.GetScenePending(1, 10).Single(k => k.Id == id2);
        Add("b.jpg", "bb", mtime: s_mtime.AddHours(1));   // 分析途中文件变了
        Assert.False(_db.SaveSceneEmbedding(key2, 1, SceneScanState.Done, VectorOf("b"), DateTime.UtcNow));
        Assert.Equal(0, Scalar("SELECT COUNT(*) FROM scene_embeddings;"));
    }

    [Fact]
    public async Task ChangedFile_DropsEmbedding()
    {
        long id = Add("a.jpg", "a");
        await using var a = Analyzer();
        await RunAsync(a);
        Assert.Single(_db.GetSceneEmbeddings(1));

        // 文件被改了：扫描时删掉这张的特征（缩略图也要重新生成）
        Add("a.jpg", "b", mtime: s_mtime.AddHours(1), thumbReady: false);
        Assert.Equal(0, Scalar($"SELECT COUNT(*) FROM scene_embeddings WHERE photo_id = {id};"));
        ThumbReady(id);
        _source.Calls.Clear();
        await RunAsync(a);
        Assert.Equal(["a.jpg"], Names());
        Assert.Equal(0.8f, _db.GetSceneEmbeddings(1).Single().Vector['b' % Dim], 2);
    }

    [Fact]
    public async Task NewModelVersion_AnalyzesAgain()
    {
        Add("a.jpg", "a");
        await using var a = Analyzer();
        await RunAsync(a);
        Assert.Equal(1, a.ModelVersion);

        _modelVersion = 2;   // 下载了新的模型包
        _source.Calls.Clear();
        await RunAsync(a);
        Assert.Equal(2, a.ModelVersion);
        Assert.Equal(["a.jpg"], Names());
        Assert.Single(_db.GetSceneEmbeddings(2));
        Assert.Empty(_db.GetSceneEmbeddings(1));
    }

    [Fact]
    public async Task NoModelPackage_Unavailable_UntilDownloaded()
    {
        Add("a.jpg", "a");
        _modelVersion = null;
        await using var a = Analyzer();
        Assert.Equal(ScenePhase.Unavailable, a.Status.Phase);
        await RunAsync(a);
        Assert.Equal(ScenePhase.Unavailable, a.Status.Phase);
        Assert.Null(a.Status.LastError);   // 只是还没下载
        Assert.Empty(_engines);
        Assert.Empty(_source.Calls);

        _modelVersion = 1;   // 下载好了
        await RunAsync(a);
        Assert.Equal(ScenePhase.Idle, a.Status.Phase);
        Assert.Single(_db.GetSceneEmbeddings(1));
    }

    [Fact]
    public async Task BrokenModel_Unavailable_NothingSaved()
    {
        Add("a.jpg", "a");
        await using var a = Analyzer(failLoad: true);
        await RunAsync(a);
        Assert.Equal(ScenePhase.Unavailable, a.Status.Phase);
        Assert.Contains("坏了", a.Status.LastError);
        Assert.Equal(1, _db.GetSceneStats(1).Pending);
    }

    [Fact]
    public async Task UnreadableSkipped_UndecodableFailed()
    {
        Add("locked.jpg", "!io", secondsAgo: 0);
        Add("nothumb.jpg", "!none", secondsAgo: 1);
        long bad = Add("bad.jpg", "!bad", secondsAgo: 2);
        Add("ok.jpg", "a", secondsAgo: 3);
        await using var a = Analyzer();
        await RunAsync(a);

        var st = _db.GetSceneStats(1);
        Assert.Equal((1, 1, 2), (st.Done, st.Failed, st.Pending));   // 读不了、没缩略图的这次跳过
        Assert.Contains("bad.jpg", a.Status.LastError);
        Assert.Equal(2, Scalar($"SELECT state FROM scene_embeddings WHERE photo_id = {bad};"));
        Assert.Single(_db.GetSceneEmbeddings(1));   // 失败的不进搜索

        // 同一次运行里不反复重试
        _source.Calls.Clear();
        await RunAsync(a);
        Assert.Empty(_source.Calls);
    }

    [Fact]
    public async Task WaitsWhilePaused()
    {
        Add("a.jpg", "a");
        bool paused = true;
        await using var a = Analyzer(paused: () => Volatile.Read(ref paused));
        a.Request();
        var deadline = DateTime.UtcNow.AddSeconds(5);
        while (a.Status.Phase != ScenePhase.Waiting && DateTime.UtcNow < deadline) await Task.Delay(20);
        Assert.Equal(ScenePhase.Waiting, a.Status.Phase);
        Assert.Empty(_source.Calls);
        Volatile.Write(ref paused, false);
        await a.WhenIdleAsync().WaitAsync(TimeSpan.FromSeconds(20));
        Assert.Single(_source.Calls);
    }

    [Fact]
    public async Task NewPhotos_AreAnalyzedOnceTheirThumbnailsAreSaved()
    {
        // 和应用一样接：扫描完马上叫一次分析（这时缩略图都还没生成），之后靠 StatesSaved 再叫
        var ids = Enumerable.Range(0, 5).Select(i => Add($"new{i}.jpg", "a", secondsAgo: i, thumbReady: false)).ToList();
        await using var thumbs = new ThumbnailService(_db, new CopyEncoder(), _dir.File("thumbs"), workerCount: 2);
        await using var a = Analyzer(paused: () => thumbs.GetStats().IsBackgroundRunning);
        thumbs.StatesSaved += (_, _) => a.Request();
        a.Request();
        await a.WhenIdleAsync().WaitAsync(TimeSpan.FromSeconds(20));
        Assert.Equal(0, _db.GetSceneStats(1).Done);

        thumbs.StartBackgroundFill();
        var deadline = DateTime.UtcNow.AddSeconds(15);
        while (_db.GetSceneStats(1).Done < ids.Count && DateTime.UtcNow < deadline) await Task.Delay(50);
        Assert.Equal(ids.Count, _db.GetSceneStats(1).Done);
    }

    private sealed class CopyEncoder : IThumbnailEncoder
    {
        public async Task<(int Width, int Height)> CreateThumbnailAsync(string sourcePath, string destinationPath, int targetShortSide,
            int maxLongSide, EditRecipe? recipe, string? liveVideoPath, CancellationToken ct)
        {
            await Task.Delay(30, ct);
            File.Copy(sourcePath, destinationPath);
            return (40, 30);
        }
    }

    [Fact]
    public async Task GpuError_FallsBackToCpu_AndRetriesThePhoto()
    {
        Add("gpu.jpg", "!gpu", secondsAgo: 0);
        Add("later.jpg", "a", secondsAgo: 10);
        await using var a = Analyzer();
        await RunAsync(a);

        Assert.Equal(2, _engines.Count);
        Assert.True(_engines[0].Disposed);
        Assert.Equal(InferenceDevice.Cpu, _engines[1].Device);
        Assert.Equal(InferenceDevice.Cpu, a.Status.Device);
        Assert.Contains("改用 CPU", a.Status.LastError);
        Assert.Equal(2, _db.GetSceneStats(1).Done);
    }

    [Fact]
    public async Task TurningOff_DeletesEverything_AndStops()
    {
        Add("a.jpg", "a");
        Add("b.jpg", "!bad");
        await using var a = Analyzer();
        await RunAsync(a);
        Assert.Equal(2, Scalar("SELECT COUNT(*) FROM scene_embeddings;"));

        await a.DisableAndDeleteAllAsync();
        Assert.Equal(0, Scalar("SELECT COUNT(*) FROM scene_embeddings;"));
        Assert.Equal(ScenePhase.Off, a.Status.Phase);
        Assert.False(a.Enabled);

        _source.Calls.Clear();
        await RunAsync(a);
        Assert.Empty(_source.Calls);

        a.Enable();
        await a.WhenIdleAsync().WaitAsync(TimeSpan.FromSeconds(20));
        Assert.Single(_db.GetSceneEmbeddings(1));
    }

    [Fact]
    public async Task StartDisabled_DoesNotRun()
    {
        Add("a.jpg", "a");
        await using var a = Analyzer();
        a.StartDisabled();
        await RunAsync(a);
        Assert.Empty(_source.Calls);
        Assert.Equal(ScenePhase.Off, a.Status.Phase);
    }

    [Fact]
    public async Task MovingIntoVault_OrDeleting_DropsEmbedding()
    {
        long secret = Add("secret.jpg", "s", secondsAgo: 0);
        long gone = Add("gone.jpg", "g", secondsAgo: 1);
        long other = Add("other.jpg", "o", secondsAgo: 2);
        await using var a = Analyzer();
        await RunAsync(a);

        _db.DeletePhotoRecordsSecurely([secret]);   // 移进私密相册
        _db.DeletePhotoRecords([gone]);
        Assert.Equal([other], _db.GetSceneEmbeddings(1).Select(e => e.PhotoId).ToArray());
        Assert.Equal(1, Scalar("SELECT COUNT(*) FROM scene_embeddings;"));
    }
}
