using Microsoft.Data.Sqlite;
using SmartPhoto.Core;
using SmartPhoto.Core.Faces;
using SmartPhoto.Core.Storage;
using SmartPhoto.Tests.Support;

namespace SmartPhoto.Tests;

/// <summary>
/// 后台识别人物和宠物（docs/design/people-pets.md 第 2 步）：数据库 v16、FaceAnalyzer、隐私。
/// 用假的解码和假的识别引擎（文件内容就是「照片里有什么」），不用模型。
/// </summary>
public sealed class FaceAnalyzerTests : IDisposable
{
    private readonly TempDir _dir = new();
    private readonly LibraryDatabase _db;
    private readonly long _folder;
    private readonly FakeSource _source = new();
    private static readonly DateTime s_mtime = new(2026, 5, 1, 0, 0, 0, DateTimeKind.Utc);

    public FaceAnalyzerTests()
    {
        _db = new LibraryDatabase(_dir.File("library.db"));
        _folder = _db.AddFolder(_dir.File("lib")).Id;
    }

    public void Dispose() => _dir.Dispose();

    /// <summary>
    /// 写一个文件并入库。内容是「照片里有什么」：每个字一张脸 / 一只猫狗（P 人、p 不能分组的人、C 猫、D 狗），
    /// 后面跟一个数字时是「谁」（"P1" 是 1 号人、"C2" 是 2 号猫：同一个数字特征相同，不同数字特征正交）；
    /// "!io" 读不了，"!bad" 解不了，"!gpu" 显卡上识别出错。
    /// </summary>
    private long Add(string name, string content, int secondsAgo = 0, DateTime? mtime = null)
    {
        var path = _dir.Write(@"lib\" + name, System.Text.Encoding.UTF8.GetBytes(content));
        _db.UpsertPhotos([new PhotoFileRecord(_folder, name, new FileInfo(path).Length, mtime ?? s_mtime, "jpg",
            new PhotoMetadata { TakenAt = new DateTime(2026, 5, 31).AddSeconds(-secondsAgo), TakenAtSource = TakenAtSource.ExifOriginal }, 1)]);
        return IdOf(path);
    }

    private long IdOf(string path) => _db.IdOfPath(path) ?? throw new InvalidOperationException(path);

    private sealed class FakeSource : IFaceImageSource
    {
        public readonly List<string> Calls = [];
        public string LastContent = "";
        public int Serial;

        public Task<BgraImage> DecodeAsync(string path, CancellationToken ct)
        {
            var text = File.ReadAllText(path);
            if (text == "!io") throw new IOException("被占用");
            if (text == "!bad") throw new InvalidDataException("解不了");
            lock (Calls) Calls.Add(Path.GetFileName(path));
            LastContent = text;
            return Task.FromResult(new BgraImage(new byte[4 * 4 * 4], 4, 4));
        }
    }

    private sealed class FakeEngine(FakeSource source, InferenceDevice device) : IFaceEngine
    {
        public InferenceDevice Device => device;
        public bool Disposed;

        public List<RecognizedFace> Recognize(BgraImage image, CancellationToken ct)
        {
            if (Disposed) throw new ObjectDisposedException("engine");
            var text = source.LastContent;
            if (text == "!gpu" && device == InferenceDevice.DirectML) throw new InvalidOperationException("设备丢失");
            var list = new List<RecognizedFace>();
            int i = 0;
            for (int n = 0; n < text.Length; n++)
            {
                char c = text[n];
                var kind = c switch { 'C' => FaceKind.Cat, 'D' => FaceKind.Dog, _ => FaceKind.Person };
                if (c is not ('P' or 'p' or 'C' or 'D')) continue;
                var emb = new float[kind == FaceKind.Person ? 128 : 384];
                if (n + 1 < text.Length && char.IsAsciiDigit(text[n + 1]))
                {
                    // 同一个人的每张脸稍有不同（相似度约 0.89：不算「同一张照片」），不同的人正交
                    emb[100 + text[n + 1] - '0'] = 0.944f;
                    emb[Interlocked.Increment(ref source.Serial) % 60] = 0.330f;
                }
                else { emb[i % emb.Length] = 0.6f; emb[(i + 1) % emb.Length] = 0.8f; }
                float[] lm = kind == FaceKind.Person ? [.1f, .2f, .3f, .2f, .2f, .3f, .1f, .4f, .3f, .4f] : [];
                list.Add(new RecognizedFace(kind, 0.1f * i, 0.2f, 0.25f, 0.3f, 0.9f, lm,
                    new FaceQuality(100, 0, 0.5f, 50, c != 'p'), emb));
                i++;
            }
            return list;
        }

        public void Dispose() => Disposed = true;
    }

    private readonly List<FakeEngine> _engines = [];

    private FaceAnalyzer Analyzer(int version = 1, Func<bool>? paused = null, bool failLoad = false, bool noGpu = false) =>
        new(_db, _source, gpu =>
        {
            if (failLoad) throw new FaceModelsUnavailableException("缺模型文件 a.onnx");
            var e = new FakeEngine(_source, gpu && !noGpu ? InferenceDevice.DirectML : InferenceDevice.Cpu);
            lock (_engines) _engines.Add(e);
            return e;
        }, version) { IsPaused = paused ?? (() => false) };

    private static async Task RunAsync(FaceAnalyzer a)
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

    private long InsertPerson(string? name)
    {
        using var conn = new SqliteConnection($"Data Source={_db.DatabasePath}");
        conn.Open();
        using var cmd = conn.CreateCommand();
        cmd.CommandText = "INSERT INTO persons(kind, name, created_at) VALUES (0, $n, 0); SELECT last_insert_rowid();";
        cmd.Parameters.AddWithValue("$n", (object?)name ?? DBNull.Value);
        return (long)cmd.ExecuteScalar()!;
    }

    private void Assign(long faceId, long personId)
    {
        using var conn = new SqliteConnection($"Data Source={_db.DatabasePath}");
        conn.Open();
        using var cmd = conn.CreateCommand();
        cmd.CommandText = "UPDATE faces SET person_id = $p WHERE id = $f; UPDATE persons SET cover_face_id = $f WHERE id = $p;";
        cmd.Parameters.AddWithValue("$p", personId);
        cmd.Parameters.AddWithValue("$f", faceId);
        cmd.ExecuteNonQuery();
    }

    [Fact]
    public async Task RecognizesAll_NewestFirst_AndStoresFaces()
    {
        long family = Add("family.jpg", "PPC", secondsAgo: 10);
        long empty = Add("landscape.jpg", "", secondsAgo: 5);
        long dog = Add("dog.jpg", "Dp");
        await using var a = Analyzer();
        int changed = 0;
        a.ResultsChanged += (_, _) => Interlocked.Increment(ref changed);
        await RunAsync(a);

        Assert.Equal(["dog.jpg", "landscape.jpg", "family.jpg"], _source.Calls);   // 新照片优先
        Assert.Equal(new FaceStats(3, 3, 0, Faces: 3, GroupableFaces: 2, Pets: 2), _db.GetFaceStats(1));
        Assert.Empty(_db.GetFaces(empty));

        var f = _db.GetFaces(family);
        Assert.Equal([FaceKind.Person, FaceKind.Person, FaceKind.Cat], f.Select(x => x.Kind));
        Assert.Equal(0.1f, f[1].X, 5);
        Assert.Equal([.1f, .2f, .3f, .2f, .2f, .3f, .1f, .4f, .3f, .4f], f[0].Landmarks);
        Assert.Equal(128, f[0].Embedding.Length);
        Assert.Equal(0.8f, f[0].Embedding[1]);                    // 人：float32 原样
        Assert.Equal(384, f[2].Embedding.Length);
        Assert.Equal(0.6f, f[2].Embedding[2], 3);                 // 猫狗：float16
        Assert.Empty(f[2].Landmarks);
        Assert.All(f, x => Assert.Null(x.PersonId));
        Assert.False(_db.GetFaces(dog).Single(x => x.Kind == FaceKind.Person).Groupable);

        Assert.True(changed >= 1);
        Assert.Equal(FacePhase.Idle, a.Status.Phase);
        Assert.Equal(InferenceDevice.DirectML, a.Status.Device);
        Assert.True(Assert.Single(_engines).Disposed);   // 做完一轮释放模型

        // 再跑一轮：什么都不用做，也不加载模型
        _source.Calls.Clear();
        await RunAsync(a);
        Assert.Empty(_source.Calls);
        Assert.Single(_engines);
    }

    [Fact]
    public async Task NewModelVersion_RecognizesAgain_ReplacingFaces()
    {
        long id = Add("a.jpg", "PP");
        await using (var a = Analyzer(version: 1)) await RunAsync(a);
        var before = _db.GetFaces(id).Select(x => x.Id).ToList();
        _source.Calls.Clear();
        await using (var b = Analyzer(version: 2)) await RunAsync(b);
        Assert.Equal(["a.jpg"], _source.Calls);
        var after = _db.GetFaces(id);
        Assert.Equal(2, after.Count);
        Assert.DoesNotContain(after, x => before.Contains(x.Id));
        Assert.Equal(1, _db.GetFaceStats(2).Done);
        Assert.Equal(0, _db.GetFaceStats(1).Done);
    }

    [Fact]
    public async Task ChangedFile_DropsFacesAndRecognizesAgain()
    {
        long id = Add("a.jpg", "PP");
        await using var a = Analyzer();
        await RunAsync(a);
        Assert.Equal(2, _db.GetFaces(id).Count);

        // 文件被改了（大小、修改时间变了）：扫描时删掉这张照片的脸和识别记录
        Add("a.jpg", "P", mtime: s_mtime.AddHours(1));
        Assert.Empty(_db.GetFaces(id));
        Assert.Equal(1, _db.GetFaceStats(1).Pending);

        _source.Calls.Clear();
        await RunAsync(a);
        Assert.Equal(["a.jpg"], _source.Calls);
        Assert.Single(_db.GetFaces(id));
    }

    [Fact]
    public async Task UnreadableSkipped_UndecodableFailed()
    {
        long locked = Add("locked.jpg", "!io");
        long bad = Add("bad.jpg", "!bad");
        long ok = Add("ok.jpg", "P");
        await using var a = Analyzer();
        await RunAsync(a);

        var st = _db.GetFaceStats(1);
        Assert.Equal((1, 1, 1), (st.Done, st.Failed, st.Pending));   // 读不了的这次跳过，下次启动再试
        Assert.Contains("bad.jpg", a.Status.LastError);
        Assert.Single(_db.GetFaces(ok));

        // 同一次运行里不反复重试读不了的
        _source.Calls.Clear();
        await RunAsync(a);
        Assert.Empty(_source.Calls);
    }

    [Fact]
    public async Task SaveIsDropped_WhenFileChangedDuringRecognition()
    {
        long id = Add("a.jpg", "P");
        var pending = _db.GetFacePending(1, 10).Single();
        Add("a.jpg", "PP", mtime: s_mtime.AddHours(1));   // 识别途中文件变了
        Assert.False(_db.SaveFaces(id, pending.FileSize, pending.MTimeTicks, 1, FaceScanState.Done, [], DateTime.UtcNow));
        Assert.Equal(1, _db.GetFaceStats(1).Pending);
    }

    [Fact]
    public async Task WaitsWhilePaused()
    {
        Add("a.jpg", "P");
        bool paused = true;
        await using var a = Analyzer(paused: () => Volatile.Read(ref paused));
        a.Request();
        var deadline = DateTime.UtcNow.AddSeconds(5);
        while (a.Status.Phase != FacePhase.Waiting && DateTime.UtcNow < deadline) await Task.Delay(20);
        Assert.Equal(FacePhase.Waiting, a.Status.Phase);
        Assert.Empty(_source.Calls);
        Assert.Empty(_engines);   // 暂停时模型也不加载
        Volatile.Write(ref paused, false);
        await a.WhenIdleAsync().WaitAsync(TimeSpan.FromSeconds(20));
        Assert.Single(_source.Calls);
    }

    /// <summary>「简单看图和调色」（docs/design/update-and-purpose.md 第 5 节）：一直暂停、中途退出，再换回来，人和名字都在，接着识别。</summary>
    [Fact]
    public async Task PausedForLong_KeepsPeopleAndNames_ThenContinues()
    {
        Add("a.jpg", "P");
        await using (var full = Analyzer()) await RunAsync(full);
        Assign(Scalar("SELECT id FROM faces"), InsertPerson("小明"));
        long faces = Scalar("SELECT COUNT(*) FROM faces");

        Add("b.jpg", "P", secondsAgo: 5);
        await using (var simple = Analyzer(paused: () => true))
        {
            simple.Request();
            var deadline = DateTime.UtcNow.AddSeconds(5);
            while (simple.Status.Phase != FacePhase.Waiting && DateTime.UtcNow < deadline) await Task.Delay(20);
            Assert.Equal(FacePhase.Waiting, simple.Status.Phase);
        }
        Assert.Equal(faces, Scalar("SELECT COUNT(*) FROM faces"));
        Assert.Equal(1, Scalar("SELECT COUNT(*) FROM persons WHERE name = '小明'"));

        await using (var again = Analyzer()) await RunAsync(again);
        Assert.Equal(0, _db.GetFaceStats(1).Pending);
        Assert.True(Scalar("SELECT COUNT(*) FROM faces") > faces);
        Assert.Equal(1, Scalar("SELECT COUNT(*) FROM persons WHERE name = '小明'"));
    }

    [Fact]
    public async Task MissingModels_Unavailable_NothingSaved()
    {
        Add("a.jpg", "P");
        await using var a = Analyzer(failLoad: true);
        await RunAsync(a);
        Assert.Equal(FacePhase.Unavailable, a.Status.Phase);
        Assert.Contains("a.onnx", a.Status.LastError);
        Assert.Equal(1, _db.GetFaceStats(1).Pending);
    }

    [Fact]
    public async Task GpuError_FallsBackToCpu_AndRetriesThePhoto()
    {
        long gpu = Add("gpu.jpg", "!gpu", secondsAgo: 0);
        long later = Add("later.jpg", "P", secondsAgo: 10);
        await using var a = Analyzer();
        await RunAsync(a);

        Assert.Equal(2, _engines.Count);
        Assert.Equal(InferenceDevice.DirectML, _engines[0].Device);
        Assert.True(_engines[0].Disposed);
        Assert.Equal(InferenceDevice.Cpu, _engines[1].Device);
        Assert.Equal(InferenceDevice.Cpu, a.Status.Device);
        Assert.Contains("改用 CPU", a.Status.LastError);
        Assert.Equal(2, _db.GetFaceStats(1).Done);   // 出错的那张换 CPU 后做完了，后面的也在 CPU 上做
        Assert.Single(_db.GetFaces(later));
    }

    [Fact]
    public async Task TurningOff_DeletesEverything_AndStops()
    {
        long id = Add("a.jpg", "PPC");
        await using var a = Analyzer();
        await RunAsync(a);
        long p = InsertPerson("小坤坤");
        Assign(_db.GetFaces(id)[0].Id, p);

        await a.DisableAndDeleteAllAsync();
        Assert.Equal(0, Scalar("SELECT (SELECT COUNT(*) FROM faces) + (SELECT COUNT(*) FROM persons) + (SELECT COUNT(*) FROM face_rejections) + (SELECT COUNT(*) FROM face_scans);"));
        Assert.Equal(FacePhase.Off, a.Status.Phase);
        Assert.False(a.Enabled);

        // 关着的时候不识别
        _source.Calls.Clear();
        await RunAsync(a);
        Assert.Empty(_source.Calls);

        // 再打开：从头识别
        a.Enable();
        await a.WhenIdleAsync().WaitAsync(TimeSpan.FromSeconds(20));
        Assert.Equal(3, _db.GetFaces(id).Count);
    }

    [Fact]
    public async Task StartDisabled_DoesNotRun()
    {
        Add("a.jpg", "P");
        await using var a = Analyzer();
        a.StartDisabled();
        await RunAsync(a);
        Assert.Empty(_source.Calls);
        Assert.Equal(FacePhase.Off, a.Status.Phase);
    }

    [Fact]
    public async Task MovingIntoVault_DeletesFaces_AndEmptyUnnamedPersons()
    {
        long secret = Add("secret.jpg", "PP");
        long other = Add("other.jpg", "P");
        await using var a = Analyzer();
        await RunAsync(a);
        var sf = _db.GetFaces(secret);
        long named = InsertPerson("小坤坤"), unnamed = InsertPerson(null), shared = InsertPerson(null);
        Assign(sf[0].Id, named);
        Assign(sf[1].Id, unnamed);
        Assign(_db.GetFaces(other)[0].Id, shared);

        _db.DeletePhotoRecordsSecurely([secret]);

        Assert.Empty(_db.GetFaces(secret));
        Assert.Equal(0, Scalar($"SELECT COUNT(*) FROM face_scans WHERE photo_id = {secret};"));
        Assert.Equal(1, Scalar($"SELECT COUNT(*) FROM persons WHERE id = {named} AND cover_face_id IS NULL;"));   // 起了名字的留着
        Assert.Equal(0, Scalar($"SELECT COUNT(*) FROM persons WHERE id = {unnamed};"));                            // 没名字、没脸了：删
        Assert.Equal(1, Scalar($"SELECT COUNT(*) FROM persons WHERE id = {shared};"));                             // 还有别的照片
    }

    [Fact]
    public async Task DeletingPhoto_CascadesToFacesAndRejections()
    {
        long id = Add("a.jpg", "P");
        await using var a = Analyzer();
        await RunAsync(a);
        long p = InsertPerson("豆豆");
        long face = _db.GetFaces(id)[0].Id;
        using (var conn = new SqliteConnection($"Data Source={_db.DatabasePath}"))
        {
            conn.Open();
            using var cmd = conn.CreateCommand();
            cmd.CommandText = $"PRAGMA foreign_keys = ON; INSERT INTO face_rejections(face_id, person_id) VALUES ({face}, {p});";
            cmd.ExecuteNonQuery();
        }
        _db.DeletePhotoRecords([id]);
        Assert.Equal(0, Scalar("SELECT (SELECT COUNT(*) FROM faces) + (SELECT COUNT(*) FROM face_rejections) + (SELECT COUNT(*) FROM face_scans);"));
    }

    [Fact]
    public void Vectors_RoundTrip()
    {
        float[] v = [0.25f, -0.5f, 0.125f];
        Assert.Equal(12, FaceVectors.EncodeEmbedding(FaceKind.Person, v).Length);
        Assert.Equal(6, FaceVectors.EncodeEmbedding(FaceKind.Dog, v).Length);
        Assert.Equal(v, FaceVectors.DecodeEmbedding(FaceKind.Person, FaceVectors.EncodeEmbedding(FaceKind.Person, v)));
        Assert.Equal(v, FaceVectors.DecodeEmbedding(FaceKind.Cat, FaceVectors.EncodeEmbedding(FaceKind.Cat, v)));   // 这几个数 fp16 能精确表示
        Assert.Null(FaceVectors.EncodeLandmarks([]));
    }

    // ---- 第 3 步：分组 ----

    private void Exec(string sql)
    {
        using var conn = new SqliteConnection($"Data Source={_db.DatabasePath}");
        conn.Open();
        using var cmd = conn.CreateCommand();
        cmd.CommandText = "PRAGMA foreign_keys = ON; " + sql;
        cmd.ExecuteNonQuery();
    }

    /// <summary>每张照片的这一类第一张脸归到了哪个人（照片名 → person_id）。</summary>
    private Dictionary<string, long?> PersonOf(FaceKind kind, params string[] names) =>
        names.ToDictionary(n => n, n => _db.GetFaces(IdOf(_dir.File(@"lib\" + n))).First(f => f.Kind == kind).PersonId);

    private StoredFace OnlyFace(string name) => _db.GetFaces(IdOf(_dir.File(@"lib\" + name))).Single();

    [Fact]
    public async Task Groups_SamePeopleAndPets_AfterRecognizing()
    {
        for (int i = 0; i < 4; i++) Add($"a{i}.jpg", "P1", secondsAgo: i);
        for (int i = 0; i < 3; i++) Add($"b{i}.jpg", "P2C1", secondsAgo: 10 + i);
        for (int i = 0; i < 2; i++) Add($"c{i}.jpg", "P3", secondsAgo: 20 + i);
        Add("blurry.jpg", "p1p1p1");
        await using var a = Analyzer();
        await RunAsync(a);

        var a1 = PersonOf(FaceKind.Person, "a0.jpg", "a1.jpg", "a2.jpg", "a3.jpg");
        var b1 = PersonOf(FaceKind.Person, "b0.jpg", "b1.jpg", "b2.jpg");
        var cats = PersonOf(FaceKind.Cat, "b0.jpg", "b1.jpg", "b2.jpg");
        Assert.Single(a1.Values.Distinct());
        Assert.Single(b1.Values.Distinct());
        Assert.Single(cats.Values.Distinct());
        Assert.NotNull(a1["a0.jpg"]);
        Assert.NotEqual(a1["a0.jpg"], b1["b0.jpg"]);
        // 只有 2 张的不成组；不能分组的脸不参与
        Assert.All(PersonOf(FaceKind.Person, "c0.jpg", "c1.jpg", "blurry.jpg").Values, Assert.Null);

        var persons = _db.GetPersons();
        Assert.Equal(3, persons.Count);
        Assert.Equal([4, 3, 3], persons.Select(p => p.Photos));
        Assert.Equal(FaceKind.Cat, persons.Single(p => p.Id == cats["b0.jpg"]).Kind);
        Assert.All(persons, p => Assert.NotNull(p.CoverFaceId));   // 都挑了头像
        var stats = _db.GetFaceStats(1);
        Assert.Equal((2, 1), (stats.People, stats.PetGroups));
    }

    [Fact]
    public async Task NewPhotos_JoinExistingPeople_KeepingIds_AndFormNewGroups()
    {
        for (int i = 0; i < 3; i++) Add($"a{i}.jpg", "P1", secondsAgo: i);
        for (int i = 0; i < 2; i++) Add($"c{i}.jpg", "P3", secondsAgo: 20 + i);
        await using var a = Analyzer();
        await RunAsync(a);
        long p1 = PersonOf(FaceKind.Person, "a0.jpg")["a0.jpg"]!.Value;
        Exec($"UPDATE persons SET name = '小坤坤' WHERE id = {p1};");

        Add("a3.jpg", "P1", secondsAgo: -10);
        Add("c2.jpg", "P3", secondsAgo: -20);
        await RunAsync(a);

        Assert.Equal(p1, PersonOf(FaceKind.Person, "a3.jpg")["a3.jpg"]);   // 归进已有的人，id 和名字不变
        var c = PersonOf(FaceKind.Person, "c0.jpg", "c1.jpg", "c2.jpg");
        Assert.Single(c.Values.Distinct());                                   // 攒够 3 张成了新组
        Assert.NotNull(c["c0.jpg"]);
        Assert.Equal(2, _db.GetPersons().Count);
        Assert.Equal("小坤坤", _db.GetPersons().Single(p => p.Id == p1).Name);
    }

    [Fact]
    public async Task Grouping_RespectsRejections_AndUserAssignments()
    {
        for (int i = 0; i < 3; i++) Add($"a{i}.jpg", "P1", secondsAgo: i);
        for (int i = 0; i < 3; i++) Add($"b{i}.jpg", "P2", secondsAgo: 10 + i);
        await using var a = Analyzer();
        await RunAsync(a);
        long p1 = PersonOf(FaceKind.Person, "a0.jpg")["a0.jpg"]!.Value;
        long p2 = PersonOf(FaceKind.Person, "b0.jpg")["b0.jpg"]!.Value;
        long rejectedFace = OnlyFace("a2.jpg").Id;
        long movedFace = OnlyFace("b2.jpg").Id;
        // 「这不是 1 号」；用户把 b2 确认成 1 号（虽然特征不像）
        Exec($"""
            UPDATE faces SET person_id = NULL WHERE id = {rejectedFace};
            INSERT INTO face_rejections(face_id, person_id) VALUES ({rejectedFace}, {p1});
            UPDATE faces SET person_id = {p1}, assigned_by = 1 WHERE id = {movedFace};
            """);

        Add("new.jpg", "P2", secondsAgo: -5);   // 让后台再跑一轮
        await RunAsync(a);

        Assert.Null(OnlyFace("a2.jpg").PersonId);   // 拒绝过的不会再归进去
        var moved = OnlyFace("b2.jpg");
        Assert.Equal(p1, moved.PersonId);                                                 // 用户确认的不被拆开
        Assert.True(moved.UserAssigned);
        Assert.Equal(p2, PersonOf(FaceKind.Person, "new.jpg")["new.jpg"]);
    }

    [Fact]
    public void ApplyClusterPlan_SkipsWhatTheUserChangedMeanwhile()
    {
        long[] photos = [.. Enumerable.Range(0, 5).Select(i => Add($"a{i}.jpg", "P1", secondsAgo: i))];
        var faces = new List<long>();
        foreach (var ph in photos)
            _db.SaveFaces(ph, 2, s_mtime.Ticks, 1, FaceScanState.Done,
                [new RecognizedFace(FaceKind.Person, 0.1f, 0.1f, 0.2f, 0.2f, 0.9f, [], new FaceQuality(100, 0, 0.5f, 50, true), Jittered(3, (int)ph))], DateTime.UtcNow);
        faces.AddRange(_db.GetAllFaces().Select(f => f.Id));
        var (un, persons, rej) = _db.GetClusterInput(FaceKind.Person);
        Assert.Equal(5, un.Count);
        Assert.Empty(persons);
        var plan = FaceClustering.Plan(FaceKind.Person, un, persons, rej);
        Assert.Single(plan.NewGroups);

        // 算完、写之前：用户把其中 3 张放进了一个起了名字的人
        long named = InsertPerson("豆豆");
        foreach (var f in faces.Take(3)) Exec($"UPDATE faces SET person_id = {named}, assigned_by = 1 WHERE id = {f};");
        Assert.Equal(0, _db.ApplyClusterPlan(FaceKind.Person, plan, DateTime.UtcNow));   // 只剩 2 张没分组：不够成组
        Assert.Single(_db.GetPersons());

        // 归进一个已经删掉的人：不写
        var stale = new ClusterPlan([(faces[4], 999)], []);
        Assert.Equal(0, _db.ApplyClusterPlan(FaceKind.Person, stale, DateTime.UtcNow));
        // 豆豆没有头像：写的时候顺便挑一张
        Assert.NotNull(_db.GetPersons().Single().CoverFaceId);
    }

    [Fact]
    public void ApplyMerges_MovesFacesRejectionsAndName()
    {
        long[] photos = [.. Enumerable.Range(0, 4).Select(i => Add($"a{i}.jpg", "P1", secondsAgo: i))];
        foreach (var ph in photos)
            _db.SaveFaces(ph, 2, s_mtime.Ticks, 1, FaceScanState.Done,
                [new RecognizedFace(FaceKind.Person, 0.1f, 0.1f, 0.2f, 0.2f, 0.9f, [], new FaceQuality(100, 0, 0.5f, 50, true), Unit(128, 3))], DateTime.UtcNow);
        var f = _db.GetAllFaces().Select(x => x.Id).ToArray();
        long keep = InsertPerson(null), gone = InsertPerson("豆豆"), other = InsertPerson(null);
        Exec($"""
            UPDATE faces SET person_id = {keep} WHERE id IN ({f[0]}, {f[1]});
            UPDATE faces SET person_id = {gone}, assigned_by = 1 WHERE id = {f[2]};
            INSERT INTO face_rejections(face_id, person_id) VALUES ({f[3]}, {gone});
            """);

        Assert.Equal(1, _db.ApplyMerges(FaceKind.Person, [(gone, keep), (other, 999)]));   // 并进一个不存在的：跳过

        var persons = _db.GetPersons();
        Assert.DoesNotContain(persons, p => p.Id == gone);
        Assert.Equal("豆豆", persons.Single(p => p.Id == keep).Name);                     // 名字跟过来
        Assert.Equal(keep, _db.GetFaces(photos[2]).Single().PersonId);
        Assert.True(_db.GetFaces(photos[2]).Single().UserAssigned);
        Assert.Equal(keep, Scalar($"SELECT person_id FROM face_rejections WHERE face_id = {f[3]};"));   // 「这不是」也跟过来

        var (named, forbidden) = _db.GetMergeConstraints(FaceKind.Person);
        Assert.Equal([keep], named);
        Assert.Empty(forbidden);   // 被拒绝的那张没在任何组里
        Exec($"UPDATE faces SET person_id = {other} WHERE id = {f[3]};");
        Assert.Equal([(other, keep)], _db.GetMergeConstraints(FaceKind.Person).Forbidden);
    }

    /// <summary>主要在 <paramref name="axis"/> 上、每张稍有不同（<paramref name="serial"/>）的单位向量：同一个人，但不是同一张照片。</summary>
    private static float[] Jittered(int axis, int serial)
    {
        var v = new float[128];
        v[axis] = 0.944f;
        v[60 + serial % 40] = 0.330f;
        return v;
    }

    private static float[] Unit(int dim, int axis)
    {
        var v = new float[dim];
        v[axis] = 1;
        return v;
    }
}
