using System.Net;
using System.Security.Cryptography;
using SmartPhoto.Core;
using SmartPhoto.Core.Ml;
using SmartPhoto.Core.Scene;
using SmartPhoto.Core.Storage;
using SmartPhoto.Core.Timeline;

namespace SmartPhoto.Tests;

/// <summary>
/// 场景 / 物体搜索第 3 步（docs/design/scene-search.md 第 5 节、第 13 节「下载来源」）：搜索框里和别的匹配合在一起、
/// 文字模型第一次搜索时才加载、模型包的下载（续传、核对）和导入。不依赖模型，也不联网。
/// </summary>
public sealed class SceneSearchStep3Tests : IDisposable
{
    private readonly string _dir = Path.Combine(Path.GetTempPath(), "SmartPhotoTests", "scene3-" + Guid.NewGuid().ToString("N"));

    public SceneSearchStep3Tests() => Directory.CreateDirectory(_dir);

    public void Dispose()
    {
        try { Directory.Delete(_dir, recursive: true); } catch (IOException) { }
    }

    // ---------------- PhotoSearch ----------------

    private static TimelinePhoto P(long id, string rel, int year = 2026, int place = -1, MediaType type = MediaType.Photo) =>
        new(id, 0, rel, 100, 0, new DateTime(year, 5, 1).Ticks, 100, 100, 1, type, PlaceId: place);

    private static readonly string[] s_places = ["东京都", "葛飾区", "Tokyo"];

    private static readonly TimelinePhoto[] s_photos =
    [
        P(1, @"2026\IMG_0001.JPG"),
        P(2, @"2026\IMG_0002.JPG", place: 0),
        P(3, @"猫\scan.jpg", 2025),
        P(4, @"misc\a.jpg", 2019),
        P(5, @"misc\b.mp4", 2019, type: MediaType.Video),
    ];

    /// <summary>假的内容匹配：词 → 照片 id。记下被问过哪些词。</summary>
    private sealed class FakeScene(Dictionary<string, long[]> map)
    {
        public readonly List<string> Asked = [];
        public IReadOnlySet<long>? Search(string term)
        {
            Asked.Add(term);
            return map.TryGetValue(term, out var ids) ? ids.ToHashSet() : new HashSet<long>();
        }
    }

    private static long[] Run(string query, FakeScene scene, Func<string, PersonNameMatch?>? names = null) =>
        PhotoSearch.Parse(query, s_places, null, names, scene.Search) is { } f ? s_photos.Where(f).Select(p => p.Id).ToArray() : [];

    [Fact]
    public void Search_SceneMatchesAreOredWithPathMatches()
    {
        var scene = new FakeScene(new() { ["猫"] = [1, 4] });
        Assert.Equal([1, 3, 4], Run("猫", scene));   // 3 是文件夹名「猫」
    }

    [Fact]
    public void Search_EachTermMustMatch()
    {
        var scene = new FakeScene(new() { ["海边"] = [1, 4, 5] });
        Assert.Equal([4, 5], Run("海边 2019", scene));
        Assert.Equal(["海边"], scene.Asked);   // 年份不送进模型
    }

    [Fact]
    public void Search_DatesAndKeywordsAreNotSentToTheModel()
    {
        var scene = new FakeScene([]);
        Run("2019 视频 收藏 5月", scene);
        Assert.Empty(scene.Asked);
    }

    [Fact]
    public void Search_ExactPlaceNameSkipsScene()
    {
        var scene = new FakeScene(new() { ["东京都"] = [4], ["tokyo"] = [4], ["东京"] = [4] });
        Assert.Equal([2], Run("东京都", scene));
        Assert.Empty(Run("tokyo", scene));   // 不分大小写：也是地名（没有照片在 Tokyo）
        Assert.DoesNotContain("东京都", scene.Asked);
        Assert.DoesNotContain("tokyo", scene.Asked);
        // 只是地名的一部分：地名和内容都找
        Assert.Equal([2, 4], Run("东京", scene));
        Assert.Contains("东京", scene.Asked);
    }

    [Fact]
    public void Search_ExactPersonNameSkipsScene()
    {
        var scene = new FakeScene(new() { ["豆豆"] = [4] });
        PersonNameMatch? Names(string t) => t == "豆豆" ? new PersonNameMatch(true, new HashSet<long> { 1 }) : null;
        Assert.Equal([1], Run("豆豆", scene, Names));
        Assert.Empty(scene.Asked);
    }

    [Fact]
    public void Search_PartialPersonNameIsOredWithScene()
    {
        var scene = new FakeScene(new() { ["豆"] = [4] });
        PersonNameMatch? Names(string t) => t == "豆" ? new PersonNameMatch(false, new HashSet<long> { 1 }) : null;
        Assert.Equal([1, 4], Run("豆", scene, Names));
    }

    [Fact]
    public void Search_NullSceneResultMeansOnlyOtherMatches()
    {
        Assert.Equal([3], PhotoSearch.Parse("猫", s_places, null, null, _ => null) is { } f ? s_photos.Where(f).Select(p => p.Id).ToArray() : []);
    }

    // ---------------- 短语（「sunset at the beach」） ----------------

    private static long[] RunPhrase(string query, Dictionary<string, long[]> words, Dictionary<string, long[]> phrases,
        List<string>? asked = null, Func<string, PersonNameMatch?>? names = null, Dictionary<string, long[]>? tags = null) =>
        s_photos.Where(PhotoSearch.Parse(query, s_places, null, names, new FakeScene(words).Search,
            t => tags is not null && tags.TryGetValue(t, out var g) ? g.ToHashSet() : null,
            (phrase, content) =>
            {
                asked?.Add($"{phrase} [{string.Join(',', content)}]");
                return phrases.TryGetValue(phrase, out var ids) ? ids.ToHashSet() : new HashSet<long>();
            })!).Select(p => p.Id).ToArray();

    [Fact]
    public void Phrase_WholeSentenceIsOredWithEveryWord()
    {
        var asked = new List<string>();
        // 「at」「the」单独什么都匹配不到；整句匹配到 1、4
        Assert.Equal([1, 4], RunPhrase("sunset at the beach", new() { ["sunset"] = [1, 2], ["beach"] = [1] },
            new() { ["sunset at the beach"] = [1, 4] }, asked));
        Assert.Equal(["sunset at the beach [sunset,beach]"], asked);
        // 每个词都满足的（2）和整句匹配到的（4）合在一起
        Assert.Equal([2, 4], RunPhrase("cherry blossoms", new() { ["cherry"] = [2], ["blossoms"] = [2] },
            new() { ["cherry blossoms"] = [4] }));
    }

    [Fact]
    public void Phrase_StopsAtPlacesDatesKeywordsAndNames()
    {
        var asked = new List<string>();
        var phrases = new Dictionary<string, long[]> { ["sunset at the beach"] = [1, 2, 4], ["birthday cake"] = [1, 3, 4] };
        Assert.Equal([], RunPhrase("Tokyo sunset at the beach", new(), phrases, asked));   // 没有在 Tokyo 拍的
        Assert.Equal([4], RunPhrase("sunset at the beach 2019", new(), phrases, asked));
        Assert.Equal([3], RunPhrase("2025 birthday cake", new(), phrases, asked));
        Assert.Equal([], RunPhrase("birthday cake video", new(), phrases, asked));
        PersonNameMatch? Names(string t) => t == "Anna" ? new PersonNameMatch(true, new HashSet<long> { 1, 5 }) : null;
        Assert.Equal([1], RunPhrase("Anna birthday cake", new(), phrases, asked, Names));
        Assert.Equal(["sunset at the beach [sunset,beach]", "sunset at the beach [sunset,beach]", "birthday cake [birthday,cake]",
            "birthday cake [birthday,cake]", "birthday cake [birthday,cake]"], asked);
    }

    [Fact]
    public void Phrase_SmallWordsAloneDoNotBlockOtherTerms()
    {
        Assert.Equal([2], RunPhrase("东京都 in 2026", new(), new()));
        Assert.Equal([3], RunPhrase("scan in 2025", new(), new() { ["scan in"] = [3] }));
        Assert.Equal([4, 5], RunPhrase("2019 of", new(), new()));
        Assert.Empty(RunPhrase("the", new(), new()));   // 只有虚词：照旧按这个词找
    }

    [Fact]
    public void Phrase_NotUsedForSingleWordsOrCjk()
    {
        var asked = new List<string>();
        RunPhrase("beach", new(), new(), asked);
        RunPhrase("猫 海边", new(), new(), asked);
        RunPhrase("桜 さくら", new(), new(), asked);
        Assert.Empty(asked);
    }

    [Fact]
    public void Phrase_MatchesLookupTagsWithSpaces()
    {
        Assert.Equal([5], RunPhrase("Shiba Inu", new(), new(), tags: new() { ["Shiba Inu"] = [5] }));
    }

    [Fact]
    public void MatchPhrase_NeedsEveryContentWord()
    {
        // 整句的方向在 0、1 两根轴中间；照片 1 两样都像，2 只像第 0 根
        var both = new float[Dim]; both[0] = both[1] = 0.7071f;
        var items = new List<(long, float[])> { (1, both), (2, Unit(0)) };
        for (int i = 0; i < 60; i++) items.Add((100 + i, Unit(10 + i)));
        var m = new SceneMatcher(items);
        Assert.Equal([1L, 2L], m.Match(both).Order());
        Assert.Equal([1L], m.MatchPhrase(both, [Unit(0), Unit(1)]).Order());
        Assert.Equal([1L, 2L], m.MatchPhrase(both, []).Order());
    }

    [Fact]
    public void Searcher_PhraseUsesTheSameModelAndSwitch()
    {
        var b = new FakeBackend { Embeddings = [(10, Unit(0)), (11, Unit(1)), (12, Unit(0))] };
        using var s = b.Create();
        Assert.Equal([11L], s.SearchPhrase("a dog", ["dog"])!);
        Assert.Equal((1, 1), (b.Loads, b.Reads));
        b.Enabled = false;
        Assert.Null(s.SearchPhrase("a dog", ["dog"]));
    }

    // ---------------- SceneSearcher ----------------

    private const int Dim = SceneModels.Dimensions;

    private static float[] Unit(int axis)
    {
        var v = new float[Dim];
        v[axis] = 1;
        return v;
    }

    private sealed class FakeBackend
    {
        public int? Version = 1;
        public bool Enabled = true;
        public int Loads, Unloads, Reads, Encodes;
        public Exception? LoadError;
        public List<(long, float[])> Embeddings = [];

        public SceneSearcher Create() => new(
            v => { Reads++; Assert.Equal(Version, v); return [.. Embeddings]; },
            () => Version, () => Enabled,
            () =>
            {
                Loads++;
                if (LoadError is not null) throw LoadError;
                return term => { Encodes++; return Unit(term == "猫" ? 0 : 1); };
            },
            () => Unloads++);
    }

    [Fact]
    public void Searcher_LoadsEncoderOnFirstSearchAndCaches()
    {
        var b = new FakeBackend { Embeddings = [(10, Unit(0)), (11, Unit(1)), (12, Unit(0))] };
        using var s = b.Create();
        Assert.False(s.IsLoaded);
        Assert.Equal([10L, 12L], s.Search("猫")!.Order());
        Assert.Equal([10L, 12L], s.Search(" 猫 ")!.Order());   // 去掉空格，同一个词
        Assert.Equal([11L], s.Search("狗")!.Order());
        Assert.Equal((1, 1, 2), (b.Loads, b.Reads, b.Encodes));
        Assert.True(s.IsLoaded);
    }

    [Fact]
    public void Searcher_InvalidateRereadsEmbeddings()
    {
        var b = new FakeBackend { Embeddings = [(10, Unit(0))] };
        using var s = b.Create();
        Assert.Equal([10L], s.Search("猫")!);
        b.Embeddings.Add((20, Unit(0)));
        Assert.Equal([10L], s.Search("猫")!);   // 还是缓存的
        s.Invalidate();
        Assert.Equal([10L, 20L], s.Search("猫")!.Order());
        Assert.Equal((1, 2), (b.Loads, b.Reads));
    }

    [Fact]
    public void Searcher_ReturnsNullWhenOffOrNoModel()
    {
        var b = new FakeBackend { Enabled = false, Embeddings = [(10, Unit(0))] };
        using var s = b.Create();
        Assert.Null(s.Search("猫"));
        b.Enabled = true;
        b.Version = null;
        Assert.Null(s.Search("猫"));
        Assert.Equal(0, b.Loads);
        Assert.Null(s.LastError);
    }

    [Fact]
    public void Searcher_NewModelVersionReloads()
    {
        var b = new FakeBackend { Embeddings = [(10, Unit(0))] };
        using var s = b.Create();
        s.Search("猫");
        b.Version = 2;
        s.Search("猫");
        Assert.Equal((2, 2, 2), (b.Loads, b.Reads, b.Encodes));
    }

    [Fact]
    public void Searcher_LoadErrorMeansNoSceneMatches()
    {
        var b = new FakeBackend { LoadError = new SceneModelsUnavailableException("坏了"), Embeddings = [(10, Unit(0))] };
        using var s = b.Create();
        Assert.Null(s.Search("猫"));
        Assert.Equal("坏了", s.LastError);
        b.LoadError = null;
        Assert.Equal([10L], s.Search("猫")!);
        Assert.Null(s.LastError);
    }

    [Fact]
    public void Searcher_UnloadReleasesEncoder()
    {
        var b = new FakeBackend { Embeddings = [(10, Unit(0))] };
        using var s = b.Create();
        s.Search("猫");
        s.Unload();
        Assert.False(s.IsLoaded);
        Assert.Equal(1, b.Unloads);
        s.Search("猫");
        Assert.Equal(2, b.Loads);
    }

    // ---------------- 别的动物（第 4 步） ----------------

    private static float[] Vec(params (int Axis, double Value)[] parts)
    {
        var v = new float[Dim];
        foreach (var (a, x) in parts) v[a] += (float)x;
        return SceneVectors.Normalize(v);
    }

    /// <summary>
    /// 1,000 张不相干的 + 5 张狗（id 1–5）+ 5 张猫（id 6–10，对「犬」也有点像）。「犬」在第 0 维，「猫」在第 1 维；
    /// 「狗」和「犬」意思很近（余弦约 0.95），而且狗的照片对「狗」比对「犬」还像。
    /// </summary>
    private static (List<(long, float[])> Items, float[] Dog, float[] Cat, float[] DogSynonym) RivalLibrary()
    {
        var rnd = new Random(3);
        var items = new List<(long, float[])>();
        for (int i = 1; i <= 5; i++) items.Add((i, Vec((0, 0.6), (20 + i, 0.8))));
        for (int i = 6; i <= 10; i++) items.Add((i, Vec((0, 0.35), (1, 0.6), (30 + i, 0.7))));
        for (int i = 0; i < 1000; i++) items.Add((100 + i, Vec((0, rnd.NextDouble() * 0.1), (1, rnd.NextDouble() * 0.1), (50 + i % 400, 1))));
        return (items, Vec((0, 1)), Vec((1, 1)), Vec((0, 0.95), (21, 0.14), (22, 0.14), (23, 0.14), (24, 0.14), (25, 0.14)));
    }

    [Fact]
    public void Rivals_DropPhotosThatLookMoreLikeAnotherAnimal()
    {
        var (items, dog, cat, synonym) = RivalLibrary();
        Assert.True(SceneVectors.Normalize([.. dog]).Zip(synonym).Sum(p => p.First * p.Second) >= SceneRivals.SynonymCosine);
        var plain = new SceneMatcher(items);
        var ruled = new SceneMatcher(items, rivals: [cat, synonym]);
        Assert.Equal([1L, 2, 3, 4, 5, 6, 7, 8, 9, 10], plain.Match(dog).Order());
        // 猫的照片更像「猫」：去掉；「狗」意思和「犬」很近，不比（不然狗的照片会被去掉）
        Assert.Equal([1L, 2, 3, 4, 5], ruled.Match(dog).Order());
        // 搜「猫」：猫自己不和自己比
        Assert.Equal([6L, 7, 8, 9, 10], ruled.Match(cat).Order());
    }

    [Fact]
    public void Rivals_NotUsedForSmallLibraries()
    {
        var (items, dog, cat, _) = RivalLibrary();
        var small = items.Take(150).ToList();   // < MinPhotosForZ：标准分不稳，只按余弦
        Assert.Equal(new SceneMatcher(small).Match(dog).Order(), new SceneMatcher(small, rivals: [cat]).Match(dog).Order());
    }

    [Fact]
    public void Rivals_WordsAreEncodedOnceWithTheTextModel()
    {
        var b = new FakeBackend { Embeddings = [(10, Unit(0))] };
        int encodes = 0;
        using var s = new SceneSearcher(_ => [.. b.Embeddings], () => 1, () => true,
            () => t => { encodes++; return Unit(t == "猫" ? 0 : 1); }, rivalWords: ["猫", "鸟"]);
        s.Search("狗");
        s.Search("狗");
        s.Search("鱼");
        Assert.Equal(2 + 2, encodes);   // 两种别的动物各一次，「狗」「鱼」各一次
    }

    // ---------------- 男 / 女（第 4 步） ----------------

    [Fact]
    public void Gender_OnlyPlainMaleAndFemaleWords()
    {
        Assert.True(SceneGender.Of("男人"));
        Assert.True(SceneGender.Of(" MEN "));
        Assert.False(SceneGender.Of("女士"));
        Assert.False(SceneGender.Of("Female"));
        Assert.Null(SceneGender.Of("男孩"));   // 小孩不走这条（会把大人也算进来）
        Assert.Null(SceneGender.Of("猫"));
    }

    /// <summary>
    /// 有人脸的：1–15 男（第 2 维「男人」更像），16–30 女（第 3 维），31–33 两边一样，34 女但也挺像「男人」。
    /// 没人脸的：40 很像「男人」，1000–1299 不相干。
    /// </summary>
    private static (List<(long, float[])> Items, HashSet<long> Faces) GenderLibrary()
    {
        var rnd = new Random(5);
        var items = new List<(long, float[])>();
        for (int i = 1; i <= 15; i++) items.Add((i, Vec((2, 0.5), (3, 0.2), (100 + i, 0.8))));
        for (int i = 16; i <= 30; i++) items.Add((i, Vec((2, 0.2), (3, 0.5), (100 + i, 0.8))));
        for (int i = 31; i <= 33; i++) items.Add((i, Vec((2, 0.35), (3, 0.35), (100 + i, 0.8))));
        items.Add((34, Vec((2, 0.5), (3, 0.7))));
        items.Add((40, Vec((2, 0.9), (150, 0.3))));
        for (int i = 0; i < 300; i++) items.Add((1000 + i, Vec((2, rnd.NextDouble() * 0.1), (3, rnd.NextDouble() * 0.1), (200 + i % 300, 1))));
        return (items, [.. Enumerable.Range(1, 34).Select(i => (long)i)]);
    }

    [Fact]
    public void Gender_FacePhotosAreSplitByWhichWordFitsBetter()
    {
        var (items, faces) = GenderLibrary();
        var m = new SceneMatcher(items);
        (float[], float[])[] pairs = [(Unit(2), Unit(3))];
        Assert.Equal(Enumerable.Range(1, 15).Select(i => (long)i), m.MatchGender(true, pairs, faces).Order());
        Assert.Equal(Enumerable.Range(16, 15).Append(34).Select(i => (long)i), m.MatchGender(false, pairs, faces).Order());
        // 有人脸的照片太少：不比
        Assert.Empty(m.MatchGender(true, pairs, faces.Take(SceneGender.MinFacePhotos - 1).ToHashSet()));
    }

    [Fact]
    public void Gender_SearcherCombinesFaceSplitWithOtherMatches()
    {
        var (items, faces) = GenderLibrary();
        int encodes = 0, faceReads = 0;
        using var s = new SceneSearcher(_ => [.. items], () => 1, () => true,
            () => t => { encodes++; return Unit(t is "男人" or "男士" ? 2 : t == "女人" ? 3 : 9); },
            readFacePhotos: () => { faceReads++; return faces; }, genderWords: [("男人", "女人")]);
        // 有人脸的按男 / 女分（34 也挺像「男人」但更像女的：不要），没人脸的 40 照旧按标准分
        Assert.Equal(Enumerable.Range(1, 15).Append(40).Select(i => (long)i), s.Search("男士")!.Order());
        Assert.Equal(Enumerable.Range(16, 15).Append(34).Select(i => (long)i), s.Search("女人")!.Order());
        Assert.Equal(2, faceReads);
        s.Search("猫");
        Assert.Equal(2, faceReads);   // 别的词不读人脸
        Assert.Equal(2 + 3, encodes);   // 那对词各一次，「男士」「女人」「猫」各一次
    }

    // ---------------- 模型包：下载、导入 ----------------

    private const string Base = "https://example.test/pkg/";

    private static (IReadOnlyList<ModelFile> Files, Dictionary<string, byte[]> Bytes) FakePackage()
    {
        var rnd = new Random(7);
        var bytes = new Dictionary<string, byte[]>
        {
            ["a.json"] = "{\"version\":1}"u8.ToArray(),
            ["b.onnx"] = new byte[300_000],
            ["c.onnx"] = new byte[2_500_000],
        };
        rnd.NextBytes(bytes["b.onnx"]);
        rnd.NextBytes(bytes["c.onnx"]);
        var files = bytes.Select(kv => new ModelFile(kv.Key, kv.Key, Convert.ToHexStringLower(SHA256.HashData(kv.Value)), kv.Value.Length)).ToList();
        return (files, bytes);
    }

    /// <summary>
    /// 假的服务器：认 Range；<c>CutAfter</c> 字节以后断开连接（每个请求断一次，前 <c>Cuts</c> 次）；<c>Corrupt</c> 的文件给错的内容。
    /// </summary>
    private sealed class FakeServer(Dictionary<string, byte[]> files) : HttpMessageHandler
    {
        public int CutAfter = int.MaxValue;
        public int Cuts;
        public string? Corrupt;
        public int CorruptTimes = int.MaxValue;
        public bool IgnoreRange;
        public HttpStatusCode? Status;
        public readonly List<(string File, long From)> Requests = [];

        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct)
        {
            var name = request.RequestUri!.AbsolutePath.Split('/').Last();
            long from = IgnoreRange ? 0 : request.Headers.Range?.Ranges.First().From ?? 0;
            Requests.Add((name, request.Headers.Range?.Ranges.First().From ?? 0));
            if (Status is { } st) return Task.FromResult(new HttpResponseMessage(st));
            var data = files[name].ToArray();
            if (name == Corrupt && CorruptTimes-- > 0) data[^1] ^= 0xFF;
            var slice = data.AsMemory((int)from).ToArray();
            Stream body = new MemoryStream(slice);
            if (Cuts > 0 && slice.Length > CutAfter) { Cuts--; body = new CuttingStream(slice, CutAfter); }
            var resp = new HttpResponseMessage(from > 0 ? HttpStatusCode.PartialContent : HttpStatusCode.OK) { Content = new StreamContent(body) };
            return Task.FromResult(resp);
        }
    }

    /// <summary>读到 n 字节以后抛 IOException（连接被重置）。</summary>
    private sealed class CuttingStream(byte[] data, int n) : MemoryStream(data)
    {
        public override int Read(byte[] buffer, int offset, int count)
        {
            if (Position >= n) throw new IOException("连接被重置");
            return base.Read(buffer, offset, (int)Math.Min(count, n - Position));
        }

        public override ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken ct = default)
        {
            if (Position >= n) throw new IOException("连接被重置");
            return base.ReadAsync(buffer[..(int)Math.Min(buffer.Length, n - Position)], ct);
        }
    }

    private static readonly Func<int, CancellationToken, Task> NoDelay = (_, _) => Task.CompletedTask;

    private void AssertInstalled(string target, Dictionary<string, byte[]> bytes)
    {
        foreach (var (name, data) in bytes) Assert.Equal(data, File.ReadAllBytes(Path.Combine(target, name)));
        Assert.False(Directory.Exists(SceneModelPackage.PartialDirectory(target)));
    }

    [Fact]
    public async Task Download_ResumesAfterConnectionResets()
    {
        var (files, bytes) = FakePackage();
        var server = new FakeServer(bytes) { CutAfter = 1_000_000, Cuts = 2 };
        var target = Path.Combine(_dir, "scene-models");
        var reports = new List<ModelDownloadProgress>();
        await SceneModelPackage.DownloadAsync(new HttpClient(server), Base, files, target, new SyncProgress(reports.Add), default, NoDelay);
        AssertInstalled(target, bytes);
        // c.onnx 断了两次，每次从断开的地方接着下
        Assert.Equal([0L, 1_000_000L, 2_000_000L], server.Requests.Where(r => r.File == "c.onnx").Select(r => r.From));
        Assert.Equal(files.Sum(f => f.Size), reports[^1].Done);
    }

    [Fact]
    public async Task Download_KeepsPartialFilesAcrossRuns()
    {
        var (files, bytes) = FakePackage();
        var target = Path.Combine(_dir, "scene-models");
        var server = new FakeServer(bytes) { CutAfter = 1_000_000, Cuts = 100 };
        using var cts = new CancellationTokenSource();
        // 第一次：一直断，取消（像用户点了取消）
        var first = SceneModelPackage.DownloadAsync(new HttpClient(server), Base, files, target, null, cts.Token,
            (attempt, ct) => { if (attempt >= 2) cts.Cancel(); return Task.CompletedTask; });
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => first);
        Assert.False(Directory.Exists(target));
        var partialC = new FileInfo(Path.Combine(SceneModelPackage.PartialDirectory(target), "c.onnx")).Length;
        Assert.True(partialC >= 1_000_000);
        // 第二次：网络好了，已经下完的文件不再请求，c.onnx 接着下
        server.Cuts = 0;
        server.Requests.Clear();
        await SceneModelPackage.DownloadAsync(new HttpClient(server), Base, files, target, null, default, NoDelay);
        AssertInstalled(target, bytes);
        Assert.Equal([("c.onnx", partialC)], server.Requests);
    }

    [Fact]
    public async Task Download_BadHashIsRetriedOnceThenRejected()
    {
        var (files, bytes) = FakePackage();
        var target = Path.Combine(_dir, "scene-models");
        // 坏一次：重下一次就好了
        var once = new FakeServer(bytes) { Corrupt = "b.onnx", CorruptTimes = 1 };
        await SceneModelPackage.DownloadAsync(new HttpClient(once), Base, files, target, null, default, NoDelay);
        AssertInstalled(target, bytes);
        Directory.Delete(target, true);
        // 一直坏：报错，模型包文件夹不出现
        var always = new FakeServer(bytes) { Corrupt = "b.onnx" };
        var e = await Assert.ThrowsAsync<SceneModelsUnavailableException>(() =>
            SceneModelPackage.DownloadAsync(new HttpClient(always), Base, files, target, null, default, NoDelay));
        Assert.Contains("b.onnx", e.Message);
        Assert.False(Directory.Exists(target));
        Assert.False(File.Exists(Path.Combine(SceneModelPackage.PartialDirectory(target), "b.onnx")));
    }

    [Fact]
    public async Task Download_ServerWithoutRangeStartsOver()
    {
        var (files, bytes) = FakePackage();
        var target = Path.Combine(_dir, "scene-models");
        var server = new FakeServer(bytes) { CutAfter = 1_000_000, Cuts = 1, IgnoreRange = true };
        await SceneModelPackage.DownloadAsync(new HttpClient(server), Base, files, target, null, default, NoDelay);
        AssertInstalled(target, bytes);
    }

    [Fact]
    public async Task Download_NotFoundIsNotRetried()
    {
        var (files, bytes) = FakePackage();
        var server = new FakeServer(bytes) { Status = HttpStatusCode.NotFound };
        var target = Path.Combine(_dir, "scene-models");
        await Assert.ThrowsAsync<SceneModelsUnavailableException>(() =>
            SceneModelPackage.DownloadAsync(new HttpClient(server), Base, files, target, null, default, NoDelay));
        Assert.Single(server.Requests);
        Assert.False(Directory.Exists(target));
    }

    [Fact]
    public async Task Download_ReplacesBrokenPackage()
    {
        var (files, bytes) = FakePackage();
        var target = Path.Combine(_dir, "scene-models");
        Directory.CreateDirectory(target);
        File.WriteAllText(Path.Combine(target, "a.json"), "坏的");
        File.WriteAllText(Path.Combine(target, "leftover.tmp"), "x");
        await SceneModelPackage.DownloadAsync(new HttpClient(new FakeServer(bytes)), Base, files, target, null, default, NoDelay);
        AssertInstalled(target, bytes);
        Assert.False(File.Exists(Path.Combine(target, "leftover.tmp")));
    }

    [Fact]
    public async Task Import_CopiesVerifiedFiles()
    {
        var (files, bytes) = FakePackage();
        var source = Path.Combine(_dir, "downloads");
        Directory.CreateDirectory(source);
        foreach (var (name, data) in bytes) File.WriteAllBytes(Path.Combine(source, name), data);
        var target = Path.Combine(_dir, "scene-models");
        Assert.Empty(await SceneModelPackage.ImportAsync(files, source, target, null, default));
        AssertInstalled(target, bytes);
        Assert.True(File.Exists(Path.Combine(source, "c.onnx")));   // 原文件不动
    }

    [Fact]
    public async Task Import_RejectsMissingOrDifferentFiles()
    {
        var (files, bytes) = FakePackage();
        var source = Path.Combine(_dir, "downloads");
        Directory.CreateDirectory(source);
        foreach (var (name, data) in bytes) File.WriteAllBytes(Path.Combine(source, name), data);
        var target = Path.Combine(_dir, "scene-models");

        File.Delete(Path.Combine(source, "a.json"));
        Assert.Equal(["a.json"], await SceneModelPackage.ImportAsync(files, source, target, null, default));

        File.WriteAllBytes(Path.Combine(source, "a.json"), bytes["a.json"]);
        var changed = bytes["c.onnx"].ToArray();
        changed[123] ^= 1;   // 大小一样、内容不同
        File.WriteAllBytes(Path.Combine(source, "c.onnx"), changed);
        Assert.Equal(["c.onnx"], await SceneModelPackage.ImportAsync(files, source, target, null, default));
        Assert.False(Directory.Exists(target));
    }

    [Fact]
    public void Package_PinnedFilesMatchTheManifestShape()
    {
        // 应用认的模型包：清单在最前、三个模型文件都在、地址锁定到一次提交
        Assert.Equal(SceneModels.ManifestFile, SceneModelPackage.Files[0].File);
        foreach (var id in new[] { SceneModels.ImageEncoderId, SceneModels.TextEncoderId, SceneModels.TokenizerId })
            Assert.Contains(SceneModelPackage.Files, f => f.Id == id);
        Assert.All(SceneModelPackage.Files, f => Assert.Matches("^[0-9a-f]{64}$", f.Sha256));
        Assert.Matches("/resolve/[0-9a-f]{40}/$", SceneModelPackage.BaseUrl);
        Assert.InRange(SceneModelPackage.TotalBytes, 400_000_000, 500_000_000);
    }

    /// <summary>同步的 IProgress（Progress&lt;T&gt; 会投递到线程池，测试里顺序不定）。</summary>
    private sealed class SyncProgress(Action<ModelDownloadProgress> report) : IProgress<ModelDownloadProgress>
    {
        public void Report(ModelDownloadProgress value) => report(value);
    }
}
