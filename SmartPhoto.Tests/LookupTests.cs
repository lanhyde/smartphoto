using Microsoft.Data.Sqlite;
using SmartPhoto.Core;
using SmartPhoto.Core.Lookup;
using SmartPhoto.Core.Cutout;
using SmartPhoto.Core.Faces;
using SmartPhoto.Core.Memories;
using SmartPhoto.Core.Scene;
using SmartPhoto.Core.Storage;
using SmartPhoto.Core.Thumbnails;
using SmartPhoto.Core.Timeline;
using SmartPhoto.Tests.Support;

namespace SmartPhoto.Tests;

/// <summary>
/// 视觉查询的 Core（docs/design/visual-lookup.md 第 1 步）：名字表、两步认、把握分档、地标按距离筛、标签存取。
/// 用假特征（每个方向一个坐标轴），不用模型。
/// </summary>
public sealed class LookupTests : IDisposable
{
    private const int Dim = 32;
    private readonly TempDir _dir = new();

    public void Dispose() => _dir.Dispose();

    /// <summary>坐标轴方向的单位向量。</summary>
    private static float[] Axis(int k)
    {
        var v = new float[Dim];
        v[k] = 1;
        return v;
    }

    /// <summary>几个方向按权重混在一起、归一化。</summary>
    private static float[] Mix(params (int Axis, float Weight)[] parts)
    {
        var v = new float[Dim];
        foreach (var (a, w) in parts) v[a] += w;
        return SceneVectors.Normalize(v);
    }

    // 轴：0 狗、1 猫、2 鸟、3 植物、4 地标、5 美食、6 人、7 风景；10–19 名字
    private static LabelEntry Label(string id, LookupCategory c, int axis, string zh, string ja, string en,
        double? lat = null, double? lon = null, string? sci = null, string[]? aliases = null) => new()
    {
        Id = id, Category = c, Name = new LocalizedText(zh, ja, en), Scientific = sci, Aliases = aliases ?? [],
        Latitude = lat, Longitude = lon, Vector = Axis(axis),
        Wikipedia = new LocalizedText(zh, null, en),
        City = c == LookupCategory.Landmark ? new LocalizedText("东京", "東京", "Tokyo") : LocalizedText.Empty,
    };

    private static LabelTable Table() => new(3, 1,
    [
        new CategoryPrompt("dog", LookupCategory.Dog, Axis(0)),
        new CategoryPrompt("cat", LookupCategory.Cat, Axis(1)),
        new CategoryPrompt("bird", LookupCategory.Bird, Axis(2)),
        new CategoryPrompt("flower", LookupCategory.Plant, Axis(3)),
        new CategoryPrompt("landmark", LookupCategory.Landmark, Axis(4)),
        new CategoryPrompt("food", LookupCategory.Food, Axis(5)),
        new CategoryPrompt("person", null, Axis(6)),
        new CategoryPrompt("landscape", null, Axis(7)),
    ],
    [
        Label("Q1", LookupCategory.Dog, 10, "柴犬", "柴犬", "Shiba Inu", aliases: ["shiba"]),
        Label("Q2", LookupCategory.Dog, 11, "秋田犬", "秋田犬", "Akita"),
        Label("Q3", LookupCategory.Cat, 12, "暹罗猫", "シャム", "Siamese cat"),
        Label("Q4", LookupCategory.Plant, 13, "向日葵", "ヒマワリ", "sunflower", sci: "Helianthus annuus"),
        Label("Q5", LookupCategory.Plant, 14, "樱花", "サクラ", "cherry blossom"),
        Label("Q6", LookupCategory.Landmark, 15, "东京铁塔", "東京タワー", "Tokyo Tower", 35.6586, 139.7454),
        Label("Q7", LookupCategory.Landmark, 16, "埃菲尔铁塔", "エッフェル塔", "Eiffel Tower", 48.8584, 2.2945),
        Label("Q8", LookupCategory.Food, 17, "小笼包", "小籠包", "xiaolongbao"),
        Label("Q9", LookupCategory.Bird, 18, "鸵鸟", "ダチョウ", "ostrich"),
    ]);

    /// <summary>一张照片的特征：大类方向 + 名字方向（名字那部分越重越像）。</summary>
    private static float[] Photo(int categoryAxis, int labelAxis, float labelWeight = 1f) =>
        Mix((categoryAxis, 1f), (labelAxis, labelWeight));

    private static readonly GeoPoint s_nearTokyoTower = new(35.66, 139.75);   // 东京铁塔旁边几百米
    private static readonly GeoPoint s_osaka = new(34.69, 135.50);

    // ---------------- 名字表 ----------------

    [Fact]
    public void Table_RoundTripsThroughFile()
    {
        var t = Table();
        var path = _dir.File("labels.bin.gz");
        using (var f = File.Create(path)) t.Write(f);
        var back = LabelTable.Load(path);

        Assert.Equal(3, back.Version);
        Assert.Equal(1, back.ModelVersion);
        Assert.Equal(t.Categories.Select(c => (c.Key, c.Category)), back.Categories.Select(c => (c.Key, c.Category)));
        Assert.Equal(9, back.Labels.Count);
        var tower = back["Q6"]!;
        Assert.Equal("东京铁塔", tower.Name.Zh);
        Assert.Equal("東京タワー", tower.Name.Ja);
        Assert.Equal("Tokyo", tower.City.En);
        Assert.Equal(35.6586, tower.Latitude!.Value, 6);
        Assert.Equal("Tokyo Tower", tower.Wikipedia.En);
        Assert.Null(tower.Wikipedia.Ja);
        Assert.Equal("Helianthus annuus", back["Q4"]!.Scientific);
        Assert.Equal(["shiba"], back["Q1"]!.Aliases);
        Assert.False(back["Q1"]!.HasLocation);
        // 特征按半精度存：差一点点
        Assert.Equal(1f, back["Q6"]!.Vector[15], 3);
        Assert.Equal(Dim, back["Q6"]!.Vector.Length);
    }

    [Fact]
    public void Table_RejectsOtherFiles()
    {
        var path = _dir.Write("bad.gz", [0x1f, 0x8b, 8, 0, 0, 0, 0, 0, 0, 0, 3, 0, 0, 0, 0, 0, 0, 0, 0, 0]);
        Assert.ThrowsAny<Exception>(() => LabelTable.Load(path));
        Assert.Throws<ArgumentException>(() => new LabelTable(1, 1, [],
            [Label("Q1", LookupCategory.Dog, 10, "a", "a", "a"), Label("Q1", LookupCategory.Dog, 11, "b", "b", "b")]));
    }

    [Theory]
    [InlineData("柴犬")]
    [InlineData("shiba inu")]
    [InlineData("ShibaInu")]
    [InlineData("ＳＨＩＢＡ　ＩＮＵ")]   // 全角
    [InlineData(" shiba ")]             // 别名
    public void Table_FindsByAnyName(string query)
    {
        Assert.Equal(["Q1"], Table().FindByName(query).Select(l => l.Id));
    }

    [Fact]
    public void Table_FindsByScientificNameAndJapanese()
    {
        var t = Table();
        Assert.Equal("Q4", Assert.Single(t.FindByName("Helianthus annuus")).Id);
        Assert.Equal("Q6", Assert.Single(t.FindByName("東京タワー")).Id);
        Assert.Empty(t.FindByName("柴"));          // 只认完全一样的
        Assert.Empty(t.FindByName(""));
        Assert.Equal(2, t.InCategory(LookupCategory.Dog).Count);
        Assert.Empty(t.InCategory(LookupCategory.Animal));
    }

    [Fact]
    public void LocalizedText_FallsBack()
    {
        var t = new LocalizedText(null, "サクラ", "cherry");
        Assert.Equal("サクラ", t.For("zh"));
        Assert.Equal("サクラ", t.For("ja"));
        Assert.Equal("cherry", t.For("en"));
        Assert.Equal("樱花", new LocalizedText("樱花", null, null).For("en"));
    }

    [Fact]
    public void Prompts_ThreeLanguagesAndScientificName()
    {
        var s = LabelPrompts.ForLabel(LookupCategory.Plant, new LocalizedText("向日葵", "ヒマワリ", "sunflower"), "Helianthus annuus").ToList();
        Assert.Equal(["一张向日葵的照片，一种植物", "ヒマワリの写真、植物の一種", "a photo of sunflower, a type of plant", "a photo of Helianthus annuus, a type of plant"], s);
        // 学名和英文名一样、没有日文时少两句
        Assert.Equal(2, LabelPrompts.ForLabel(LookupCategory.Plant, new LocalizedText("玫瑰", null, "Rosa"), "Rosa").Count());
        Assert.Equal(3, LabelPrompts.ForCategory("狗", "犬", "dog").Count());
        // 每个要认的类都有说法，键不重复
        foreach (var c in Enum.GetValues<LookupCategory>()) Assert.Contains(LabelPrompts.Categories, p => p.Category == c);
        Assert.Equal(LabelPrompts.Categories.Count, LabelPrompts.Categories.Select(p => p.Key).Distinct().Count());
    }

    // ---------------- 认 ----------------

    [Fact]
    public void Match_ClearDogIsStrong()
    {
        var r = new LookupMatcher(Table()).Match(Photo(0, 10));
        Assert.Equal(LookupTier.Strong, r.Tier);
        Assert.Equal(LookupCategory.Dog, r.Category);
        Assert.Equal("Q1", r.Best!.Label.Id);
        Assert.True(r.Best.Probability > 0.99f);
        Assert.Equal("Q2", r.Candidates[1].Label.Id);   // 也可能是：同一类的别的
        Assert.False(r.FromCrop);
    }

    [Fact]
    public void Match_PersonAndLandscapeAreNotLookedUp()
    {
        var m = new LookupMatcher(Table());
        var person = m.Match(Mix((6, 1f), (0, 0.3f), (10, 0.3f)));   // 人抱着狗，人占大头
        Assert.Equal(LookupTier.None, person.Tier);
        Assert.Equal(LookupMiss.NoCategory, person.Miss);
        Assert.Null(person.Category);
        Assert.Equal(LookupMiss.NoCategory, m.Match(Axis(7)).Miss);
        Assert.Equal(LookupMiss.Document, m.Match(Photo(0, 10), isDocument: true).Miss);
    }

    [Fact]
    public void Match_TwoCloseNamesIsMaybe()
    {
        // 向日葵和樱花差不多像：两个都五成左右 → 可能是
        var r = new LookupMatcher(Table()).Match(Mix((3, 1f), (13, 0.5f), (14, 0.497f)));
        Assert.Equal(LookupTier.Maybe, r.Tier);
        Assert.Equal(LookupCategory.Plant, r.Category);
        Assert.InRange(r.Best!.Probability, 0.3f, 0.6f);
    }

    [Fact]
    public void Match_WeakSimilarityIsNothingEvenIfOnlyCandidate()
    {
        // 大类够了，但和名字的原始相似度低于下限：softmax 再高也不说（第 13 节第 0 步第 1 条）
        var r = new LookupMatcher(Table()).Match(Mix((2, 1f), (18, 0.15f), (20, 0.5f)));
        Assert.Equal(LookupCategory.Bird, r.Category);
        Assert.True(r.Candidates[0].Probability > 0.99f);   // 只有一种鸟
        Assert.True(r.Candidates[0].Similarity < LookupMatcher.MinSimilarity);
        Assert.Equal(LookupTier.None, r.Tier);
        Assert.Equal(LookupMiss.TooWeak, r.Miss);
        Assert.Null(r.Best);
    }

    [Fact]
    public void Match_FoodIsAtMostMaybe()
    {
        var r = new LookupMatcher(Table()).Match(Photo(5, 17));
        Assert.Equal(LookupTier.Maybe, r.Tier);
        Assert.Equal("Q8", r.Best!.Label.Id);
        Assert.Empty(LookupTags.FromResult(r));   // 「可能是」不记标签
    }

    [Fact]
    public void Match_CatsAndDogsNeverSayMaybe()
    {
        var t = Table();
        var m = new LookupMatcher(t);
        var r = m.Match(Mix((0, 1f), (10, 0.5f), (11, 0.497f)));   // 柴犬和秋田犬分不开
        Assert.Equal(LookupCategory.Dog, r.Category);
        Assert.Equal(LookupTier.None, r.Tier);
        Assert.Equal((true, false), LookupMatcher.Policy(t["Q3"]!, false));
        Assert.Equal((true, true), LookupMatcher.Policy(t["Q9"]!, false));
        Assert.Equal((false, true), LookupMatcher.Policy(t["Q4"]!, true));   // 植物最多「可能是」
        // 花色（手写的 x- 叫法）不是品种：「可能是」照说
        var coat = new LabelTable(1, 1, [new CategoryPrompt("cat", LookupCategory.Cat, Axis(1))],
        [
            Label("x-tuxedo-cat", LookupCategory.Cat, 12, "奶牛猫", "ハチワレ猫", "tuxedo cat"),
            Label("Q3", LookupCategory.Cat, 13, "暹罗猫", "シャム", "Siamese cat"),
        ]);
        var rc = new LookupMatcher(coat).Match(Mix((1, 1f), (12, 0.5f), (13, 0.497f)));
        Assert.Equal(LookupTier.Maybe, rc.Tier);
        Assert.Equal("x-tuxedo-cat", rc.Best!.Label.Id);
    }

    [Fact]
    public void Match_CoatWinsAmongCoatsWhenBreedsDiluteIt()
    {
        // 品种名很多时，奶牛猫在全部名字里只占一小份；只在花色之间比时它明显领先 → 「可能是」
        var labels = new List<LabelEntry>
        {
            Label("x-tuxedo-cat", LookupCategory.Cat, 10, "奶牛猫", "ハチワレ猫", "tuxedo cat"),
            Label("x-calico-cat", LookupCategory.Cat, 11, "三花猫", "三毛猫", "calico cat"),
            Label("x-black-cat", LookupCategory.Cat, 20, "黑猫", "黒猫", "black cat"),
        };
        for (int i = 0; i < 8; i++) labels.Add(Label($"Q{i}", LookupCategory.Cat, 12 + i, $"品种{i}", $"品種{i}", $"breed {i}"));
        var t = new LabelTable(1, 1, [new CategoryPrompt("cat", LookupCategory.Cat, Axis(1))], labels);
        var m = new LookupMatcher(t);
        var parts = new List<(int, float)> { (1, 1f), (10, 0.5f), (11, 0.47f), (20, 0.3f) };
        for (int i = 0; i < 8; i++) parts.Add((12 + i, 0.48f));
        var photo = Mix([.. parts]);
        var r = m.Match(photo);
        Assert.Equal(LookupTier.Maybe, r.Tier);
        Assert.Equal("x-tuxedo-cat", r.Best!.Label.Id);
        Assert.All(r.Candidates, c => Assert.True(LookupMatcher.IsGeneralName(c.Label)));
        Assert.Empty(LookupTags.FromResult(r));
        // 点过「不是奶牛猫」：在剩下的花色里比，说下一个
        var next = m.Match(photo, excluded: new HashSet<string> { "x-tuxedo-cat" });
        Assert.Equal(LookupTier.Maybe, next.Tier);
        Assert.Equal("x-calico-cat", next.Best!.Label.Id);
        // 三个花色分不开：不说
        parts[2] = (11, 0.5f);
        parts[3] = (20, 0.5f);
        Assert.Equal(LookupTier.None, m.Match(Mix([.. parts])).Tier);
    }

    [Fact]
    public void Match_LandmarkUsesNearbyOnly()
    {
        var m = new LookupMatcher(Table());
        // 照片更像埃菲尔铁塔，但是在东京铁塔旁边拍的：只在 3 公里内挑
        var photo = Mix((4, 1f), (16, 0.6f), (15, 0.5f));
        var anywhere = m.Match(photo);
        Assert.Equal("Q7", anywhere.Candidates[0].Label.Id);
        Assert.Equal(LookupTier.Maybe, anywhere.Tier);           // 没有位置：最多「可能是」
        var tokyo = m.Match(photo, location: s_nearTokyoTower);
        Assert.Equal("Q6", tokyo.Best!.Label.Id);
        Assert.Equal(LookupTier.Strong, tokyo.Tier);              // 有位置、附近只有它、够像
        Assert.Single(tokyo.Candidates);
        var osaka = m.Match(photo, location: s_osaka);
        Assert.Equal(LookupTier.None, osaka.Tier);
        Assert.Equal(LookupMiss.NoNearbyLandmark, osaka.Miss);
        Assert.Equal(LookupCategory.Landmark, osaka.Category);
    }

    [Fact]
    public void Match_LandmarkHasHigherSimilarityFloor()
    {
        // 地标的下限比别的高（0.24）：0.20–0.24 之间的不说
        var photo = Mix((4, 1f), (15, 0.23f), (21, 0.3f));
        var r = new LookupMatcher(Table()).Match(photo, location: s_nearTokyoTower);
        Assert.InRange(r.Candidates[0].Similarity, LookupMatcher.MinSimilarity, LookupMatcher.MinLandmarkSimilarity);
        Assert.Equal(LookupTier.None, r.Tier);
    }

    [Fact]
    public void Match_ExcludedLabelsAreSkipped()
    {
        var m = new LookupMatcher(Table());
        var r = m.Match(Mix((0, 1f), (10, 1f), (11, 0.9f)), excluded: new HashSet<string> { "Q1" });
        Assert.Equal("Q2", r.Best!.Label.Id);
        Assert.DoesNotContain(r.Candidates, c => c.Label.Id == "Q1");
    }

    [Fact]
    public void Match_CropWinsWhenMoreCertain()
    {
        var m = new LookupMatcher(Table());
        // 整张：鸟很小，名字分不清（下限以下）；裁出来：鸵鸟很清楚
        var whole = Mix((2, 1f), (18, 0.1f), (7, 0.6f));
        var crop = Photo(2, 18);
        var r = m.Match(whole, crop);
        Assert.True(r.FromCrop);
        Assert.Equal(LookupTier.Strong, r.Tier);
        Assert.Equal("Q9", r.Best!.Label.Id);
        // 地标、美食不看裁框
        Assert.False(LookupMatcher.UsesCrop(LookupCategory.Landmark));
        Assert.False(LookupMatcher.UsesCrop(LookupCategory.Food));
        Assert.False(m.Match(Photo(5, 17), Photo(5, 17)).FromCrop);
    }

    [Fact]
    public void Match_AnimalAlsoComparesBirds()
    {
        // 动物园里的鸵鸟：大类说是「动物」，名字在鸟里 → 算鸟
        var t = new LabelTable(1, 1,
        [
            new CategoryPrompt("animal", LookupCategory.Animal, Axis(9)),
            new CategoryPrompt("bird", LookupCategory.Bird, Axis(2)),
        ],
        [
            Label("Q9", LookupCategory.Bird, 18, "鸵鸟", "ダチョウ", "ostrich"),
            Label("Q10", LookupCategory.Animal, 19, "双峰驼", "フタコブラクダ", "Bactrian camel"),
        ]);
        var r = new LookupMatcher(t).Match(Mix((9, 1f), (2, 0.5f), (18, 0.8f), (19, 0.3f)));
        Assert.Equal(LookupCategory.Bird, r.Category);
        Assert.Equal("Q9", r.Best!.Label.Id);
        Assert.Equal(LookupTier.Strong, r.Tier);
    }

    [Fact]
    public void Match_CategoryProbabilitySumsSamePrompts()
    {
        // 植物有两句说法：各一半也算植物
        var t = new LabelTable(1, 1,
        [
            new CategoryPrompt("flower", LookupCategory.Plant, Axis(3)),
            new CategoryPrompt("plant", LookupCategory.Plant, Axis(8)),
            new CategoryPrompt("dog", LookupCategory.Dog, Axis(0)),
            new CategoryPrompt("person", null, Axis(6)),
        ], [Label("Q4", LookupCategory.Plant, 13, "向日葵", "ヒマワリ", "sunflower")]);
        var (c, p) = new LookupMatcher(t).PickCategory(Mix((3, 1f), (8, 1f), (6, 0.99f)));
        Assert.Equal(LookupCategory.Plant, c);
        Assert.True(p > 0.5f);
    }

    [Fact]
    public void TagVersion_ChangesWithTableAndRules()
    {
        Assert.Equal(3 * 1000 + LookupMatcher.RulesVersion, new LookupMatcher(Table()).TagVersion);
    }

    // ---------------- 标签存取 ----------------

    private sealed class Library : IDisposable
    {
        public readonly TempDir Dir = new();
        public readonly LibraryDatabase Db;
        public readonly long Folder;

        public Library()
        {
            Db = new LibraryDatabase(Dir.File("library.db"));
            Folder = Db.AddFolder(Dir.File("lib")).Id;
        }

        public long Add(string name, float[]? embedding, long size = 10)
        {
            var path = Dir.Write(@"lib\" + name, new byte[size]);
            Db.UpsertPhotos([new PhotoFileRecord(Folder, name, size, new DateTime(2026, 5, 1, 0, 0, 0, DateTimeKind.Utc), "jpg",
                new PhotoMetadata { TakenAt = new DateTime(2026, 5, 31), TakenAtSource = TakenAtSource.ExifOriginal }, 1)]);
            long id = Db.IdOfPath(path)!.Value;
            Db.SetThumbnailStates([(id, ThumbnailState.Ready)]);
            if (embedding is not null)
            {
                var key = Db.GetScenePending(1, 1000).Single(k => k.Id == id);
                Assert.True(Db.SaveSceneEmbedding(key, 1, SceneScanState.Done, embedding, DateTime.UtcNow));
            }
            return id;
        }

        public long Scalar(string sql)
        {
            using var conn = new SqliteConnection($"Data Source={Dir.File("library.db")};Pooling=False");
            conn.Open();
            using var cmd = conn.CreateCommand();
            cmd.CommandText = sql;
            return (long)cmd.ExecuteScalar()!;
        }

        public void Dispose() => Dir.Dispose();
    }

    [Fact]
    public void Tags_PendingSaveAndSearch()
    {
        using var lib = new Library();
        var table = Table();
        var m = new LookupMatcher(table);
        long dog = lib.Add("dog.jpg", Photo(0, 10));
        long tower = lib.Add("tower.jpg", Mix((4, 1f), (15, 1f)));
        long person = lib.Add("person.jpg", Axis(6));
        long noEmbedding = lib.Add("new.jpg", null);
        lib.Db.SetUserLocation([tower], (s_nearTokyoTower.Lat, s_nearTokyoTower.Lon));

        var pending = lib.Db.GetLookupPending(1, m.TagVersion, 100);
        Assert.Equal(new[] { dog, tower, person }.Order(), pending.Select(p => p.PhotoId).Order());   // 没有场景特征的等着
        Assert.DoesNotContain(noEmbedding, pending.Select(p => p.PhotoId));
        Assert.Null(pending.Single(p => p.PhotoId == dog).Location);
        Assert.Equal(s_nearTokyoTower.Lat, pending.Single(p => p.PhotoId == tower).Location!.Value.Lat, 6);

        foreach (var p in pending)
            Assert.True(lib.Db.SaveLookupResult(p.PhotoId, m.TagVersion, p.RecipeHash, false, LookupTags.Analyze(m, p), DateTime.UtcNow));
        Assert.Empty(lib.Db.GetLookupPending(1, m.TagVersion, 100));
        Assert.Equal("Q1", Assert.Single(lib.Db.GetLookupTags(dog)).LabelId);
        Assert.Equal("Q6", Assert.Single(lib.Db.GetLookupTags(tower)).LabelId);
        Assert.Empty(lib.Db.GetLookupTags(person));
        Assert.Equal((3, 2), lib.Db.GetLookupStats(m.TagVersion));

        Assert.Equal([dog], LookupTags.Search(table, lib.Db, "柴犬"));
        Assert.Equal([tower], LookupTags.Search(table, lib.Db, "tokyo tower"));
        Assert.Empty(LookupTags.Search(table, lib.Db, "秋田犬"));
        Assert.Empty(LookupTags.Search(table, lib.Db, "不在表里"));

        // 表或规则换了：全部重认
        Assert.Equal(3, lib.Db.GetLookupPending(1, m.TagVersion + 1, 100).Count);
        // 场景模型换了、还没重新分析：先不认
        Assert.Empty(lib.Db.GetLookupPending(2, m.TagVersion, 100));
    }

    [Fact]
    public void Tags_NotSavedWhenSceneEmbeddingChanged()
    {
        using var lib = new Library();
        long id = lib.Add("a.jpg", Photo(0, 10));
        Assert.False(lib.Db.SaveLookupResult(id, 1, "someRecipe", false, [new LookupTag("Q1", 0.9f)], DateTime.UtcNow));
        Assert.False(lib.Db.SaveLookupResult(999, 1, null, false, [new LookupTag("Q1", 0.9f)], DateTime.UtcNow));
        Assert.Empty(lib.Db.GetLookupTags(id));
        Assert.True(lib.Db.SaveLookupResult(id, 1, null, true, [new LookupTag("Q1", 0.9f), new LookupTag("Q2", 0.7f), new LookupTag("Q3", 0.6f)], DateTime.UtcNow));
        Assert.Equal(["Q1", "Q2"], lib.Db.GetLookupTags(id).Select(t => t.LabelId));   // 最多 2 个
        Assert.Equal(1, lib.Scalar("SELECT crop FROM lookup_scans;"));
    }

    [Fact]
    public void Tags_RejectAndUndo()
    {
        using var lib = new Library();
        var table = Table();
        var m = new LookupMatcher(table);
        long id = lib.Add("dog.jpg", Mix((0, 1f), (10, 1f), (11, 0.95f)));
        void Run()
        {
            foreach (var p in lib.Db.GetLookupPending(1, m.TagVersion, 10))
                lib.Db.SaveLookupResult(p.PhotoId, m.TagVersion, p.RecipeHash, false, LookupTags.Analyze(m, p), DateTime.UtcNow);
        }
        Run();
        Assert.Equal("Q1", Assert.Single(lib.Db.GetLookupTags(id)).LabelId);

        // 不是柴犬：标签删掉、重认时跳过它（秋田犬够像就记秋田犬）
        lib.Db.RejectLookupLabel(id, "Q1", DateTime.UtcNow);
        Assert.Empty(lib.Db.GetLookupTags(id));
        Assert.Equal(["Q1"], lib.Db.GetLookupRejects(id));
        Assert.Equal(["Q1"], Assert.Single(lib.Db.GetLookupPending(1, m.TagVersion, 10)).Rejected);
        Run();
        Assert.Equal("Q2", Assert.Single(lib.Db.GetLookupTags(id)).LabelId);
        // 就算有人想写回被否掉的标签，也写不进去
        lib.Db.SaveLookupResult(id, m.TagVersion, null, false, [new LookupTag("Q1", 0.9f)], DateTime.UtcNow);
        Assert.Empty(lib.Db.GetLookupTags(id));

        // 撤销：重认，回到柴犬
        lib.Db.UndoLookupReject(id, "Q1");
        Assert.Empty(lib.Db.GetLookupRejects(id));
        Run();
        Assert.Equal("Q1", Assert.Single(lib.Db.GetLookupTags(id)).LabelId);
    }

    [Fact]
    public void Tags_GoneWhenFileChangesPhotoDeletedOrSceneSearchOff()
    {
        using var lib = new Library();
        long a = lib.Add("a.jpg", Photo(0, 10));
        long b = lib.Add("b.jpg", Photo(0, 10));
        foreach (var id in new[] { a, b })
        {
            Assert.True(lib.Db.SaveLookupResult(id, 1, null, false, [new LookupTag("Q1", 0.9f)], DateTime.UtcNow));
            lib.Db.RejectLookupLabel(id, "Q2", DateTime.UtcNow);
        }
        // 文件变了（大小不同）：认过的、标签、「不是这个」都作废
        lib.Db.UpsertPhotos([new PhotoFileRecord(lib.Folder, "a.jpg", 99, new DateTime(2026, 6, 1, 0, 0, 0, DateTimeKind.Utc), "jpg",
            new PhotoMetadata { TakenAt = new DateTime(2026, 5, 31), TakenAtSource = TakenAtSource.ExifOriginal }, 1)]);
        Assert.Empty(lib.Db.GetLookupTags(a));
        Assert.Empty(lib.Db.GetLookupRejects(a));
        Assert.Single(lib.Db.GetLookupTags(b));

        // 不在时间线上的照片搜不到（最近删除）
        lib.Db.TrashPhotos([b], DateTime.UtcNow);
        Assert.Empty(lib.Db.FindPhotosByLookupLabels(["Q1"]));

        // 关掉按内容搜索：全部删掉
        lib.Db.DeleteAllSceneData();
        Assert.Equal(0, lib.Scalar("SELECT (SELECT COUNT(*) FROM lookup_scans) + (SELECT COUNT(*) FROM lookup_tags) + (SELECT COUNT(*) FROM lookup_rejects);"));
    }

    // ---------------- 第 2 步：后台、裁框、搜索 ----------------

    /// <summary>假的裁框模型：找到的框、裁出来的特征都是固定的。</summary>
    private sealed class FakeCropEngine(IReadOnlyList<ObjectBox> boxes, float[] crop) : ILookupCropEngine
    {
        public int Detects, Encodes;
        public bool Disposed;
        public InferenceDevice Device => InferenceDevice.Cpu;
        public IReadOnlyList<ObjectBox> Detect(BgraImage image) { Detects++; return boxes; }
        public float[] Encode(BgraImage image) { Encodes++; Assert.Equal(SceneImageEncoder.InputSize, image.Width); return crop; }
        public void Dispose() => Disposed = true;
    }

    private static readonly ObjectBox s_smallBird = new(14, 0.9f, 60, 60, 20, 20);

    private static (LookupAnalyzer Analyzer, List<string> Decoded, List<FakeCropEngine> Engines) Analyzer(
        Library lib, int sceneVersion = 1, IReadOnlyList<ObjectBox>? boxes = null, bool cropInBackground = true)
    {
        var decoded = new List<string>();
        var engines = new List<FakeCropEngine>();
        var a = new LookupAnalyzer(lib.Db, Table1, () => sceneVersion,
            (path, _) =>
            {
                lock (decoded) decoded.Add(Path.GetFileName(path));
                return Task.FromResult(new BgraImage(new byte[100 * 100 * 4], 100, 100));
            },
            _ =>
            {
                var e = new FakeCropEngine(boxes ?? [s_smallBird], Photo(2, 18));
                engines.Add(e);
                return e;
            }) { CropInBackground = cropInBackground };
        return (a, decoded, engines);
    }

    /// <summary>和场景模型版本 1 对得上的表。</summary>
    private static LabelTable Table1() => new(3, 1, Table().Categories, Table().Labels);

    /// <summary>远处的小鸟：整张认不出来。</summary>
    private static float[] FarBird() => Mix((2, 1f), (18, 0.1f), (7, 0.6f));

    [Fact]
    public async Task Analyzer_TagsLibraryAndCropsOnlyUnsureAnimals()
    {
        using var lib = new Library();
        long dog = lib.Add("dog.jpg", Photo(0, 10));
        long bird = lib.Add("bird.jpg", FarBird());
        long person = lib.Add("person.jpg", Axis(6));
        var (a, decoded, engines) = Analyzer(lib);
        await using (a)
        {
            bool changed = false;
            a.ResultsChanged += (_, _) => changed = true;
            a.Request();
            await a.WhenIdleAsync();
            Assert.True(changed);
            Assert.Equal(LookupPhase.Idle, a.Status.Phase);
        }
        Assert.Equal("Q1", Assert.Single(lib.Db.GetLookupTags(dog)).LabelId);
        Assert.Equal("Q9", Assert.Single(lib.Db.GetLookupTags(bird)).LabelId);
        Assert.Empty(lib.Db.GetLookupTags(person));
        // 只有小鸟那张解了原图、裁了框；狗已经「很像」，人不是要认的
        Assert.Equal(["bird.jpg"], decoded);
        Assert.Equal(1, lib.Scalar($"SELECT crop FROM lookup_scans WHERE photo_id = {bird};"));
        Assert.Equal(0, lib.Scalar($"SELECT crop FROM lookup_scans WHERE photo_id = {dog};"));
        // 模型做完一轮就释放
        Assert.True(Assert.Single(engines).Disposed);
        Assert.Empty(lib.Db.GetLookupPending(1, new LookupMatcher(Table1()).TagVersion, 10));
    }

    [Fact]
    public async Task Analyzer_DoesNotCropByDefault()
    {
        using var lib = new Library();
        long bird = lib.Add("bird.jpg", FarBird());
        var (a, decoded, engines) = Analyzer(lib, cropInBackground: false);
        await using (a) { a.Request(); await a.WhenIdleAsync(); }
        Assert.Empty(decoded);
        Assert.Empty(engines);
        Assert.Empty(lib.Db.GetLookupTags(bird));
        Assert.Equal(1, lib.Scalar("SELECT COUNT(*) FROM lookup_scans;"));
    }

    [Fact]
    public async Task Analyzer_NoFittingBoxKeepsWholeImageResult()
    {
        using var lib = new Library();
        long bird = lib.Add("bird.jpg", FarBird());
        // 猫的框、太大的鸟框都不算
        var (a, _, engines) = Analyzer(lib, boxes: [s_smallBird with { Class = 15 }, new ObjectBox(14, 0.9f, 0, 0, 90, 90)]);
        await using (a) { a.Request(); await a.WhenIdleAsync(); }
        Assert.Empty(lib.Db.GetLookupTags(bird));
        Assert.Equal(0, lib.Scalar($"SELECT crop FROM lookup_scans WHERE photo_id = {bird};"));
        Assert.Equal(0, Assert.Single(engines).Encodes);
    }

    [Fact]
    public async Task Analyzer_EditedPhotoNotCroppedFromOriginal()
    {
        using var lib = new Library();
        long bird = lib.Add("bird.jpg", FarBird());
        lib.Db.SaveEdit(bird, new Core.Editing.EditRecipe { Geometry = new Core.Editing.GeometrySettings { QuarterTurns = 1 } });
        var (a, decoded, _) = Analyzer(lib);
        await using (a) { a.Request(); await a.WhenIdleAsync(); }
        Assert.Empty(decoded);   // 编辑过：原图和特征对不上，不裁
        Assert.Equal(1, lib.Scalar("SELECT COUNT(*) FROM lookup_scans;"));
    }

    [Fact]
    public async Task Analyzer_SkipsDocuments()
    {
        using var lib = new Library();
        long receipt = lib.Add("receipt.jpg", Mix((0, 1f), (10, 1f), (25, 1f)));   // 印着柴犬的小票
        long dog = lib.Add("dog.jpg", Photo(0, 10));
        var prompts = DocumentPhotos.AllPrompts.Select((_, i) => i < DocumentPhotos.DocumentPrompts.Count ? Axis(25) : Axis(26)).ToList();
        var (a, _, _) = Analyzer(lib);
        a.DocumentPrompts = v => { Assert.Equal(1, v); return prompts; };
        await using (a) { a.Request(); await a.WhenIdleAsync(); }
        Assert.Empty(lib.Db.GetLookupTags(receipt));
        Assert.Single(lib.Db.GetLookupTags(dog));
    }

    [Fact]
    public async Task Analyzer_OffOrUnavailable()
    {
        using var lib = new Library();
        lib.Add("dog.jpg", Photo(0, 10));
        // 场景搜索关着：不做
        var (off, _, _) = Analyzer(lib);
        off.IsEnabled = () => false;
        await using (off)
        {
            off.Request();
            await off.WhenIdleAsync();
            Assert.Equal(LookupPhase.Off, off.Status.Phase);
        }
        // 名字表和场景模型的版本对不上：不可用
        var (other, _, _) = Analyzer(lib, sceneVersion: 2);
        await using (other)
        {
            other.Request();
            await other.WhenIdleAsync();
            Assert.Equal(LookupPhase.Unavailable, other.Status.Phase);
        }
        // 名字表读不了
        await using (var none = new LookupAnalyzer(lib.Db, () => throw new InvalidDataException(), () => 1))
        {
            none.Request();
            await none.WhenIdleAsync();
            Assert.Equal(LookupPhase.Unavailable, none.Status.Phase);
            Assert.NotNull(none.Status.LastError);
        }
        Assert.Equal(0, lib.Scalar("SELECT COUNT(*) FROM lookup_scans;"));
    }

    [Fact]
    public async Task LookupNow_ReportsCropRegionWhenCropWins()
    {
        using var lib = new Library();
        long small = lib.Add("small.jpg", Mix((2, 1f), (18, 0.1f), (7, 0.6f)));
        var (a, _, _) = Analyzer(lib, cropInBackground: false);
        await using (a)
        {
            var r = await a.LookupNowAsync(small, CancellationToken.None);
            Assert.True(r!.FromCrop);
            // 假图 100×100，框在 (60, 60) 20×20：大图里按相对坐标框出来
            Assert.Equal(new LookupRegion(0.6f, 0.6f, 0.2f, 0.2f), r.CropRegion);
        }
    }

    [Fact]
    public async Task LookupNow_CropsEvenWhenStrongAndNeedsEmbedding()
    {
        using var lib = new Library();
        long bird = lib.Add("bird.jpg", Photo(2, 18));
        long fresh = lib.Add("new.jpg", null);
        var (a, decoded, engines) = Analyzer(lib, cropInBackground: false);
        await using (a)
        {
            var r = await a.LookupNowAsync(bird, CancellationToken.None);
            Assert.Equal("Q9", r!.Best!.Label.Id);
            Assert.Equal(["bird.jpg"], decoded);   // 现查时要裁的类都裁（面板里要框出来）
            Assert.True(Assert.Single(engines).Disposed);   // 后台没在跑：用完就放
            Assert.Null(await a.LookupNowAsync(fresh, CancellationToken.None));   // 还没分析
        }
        Assert.Equal(0, lib.Scalar("SELECT COUNT(*) FROM lookup_scans;"));   // 现查不写数据库
    }

    [Fact]
    public void Crops_PickBoxAndSquare()
    {
        var boxes = new List<ObjectBox>
        {
            new(16, 0.95f, 0, 0, 10, 10),       // 狗
            new(14, 0.5f, 10, 10, 10, 10),      // 鸟
            new(14, 0.8f, 50, 20, 20, 10),      // 分数更高的鸟
            new(14, 0.99f, 0, 0, 80, 80),       // 太大的鸟（整张已经是它）
            new(58, 0.9f, 30, 30, 10, 10),      // 盆栽
            new(19, 0.85f, 5, 5, 10, 10),       // 牛
        };
        Assert.Equal(0.8f, LookupCrops.PickBox(boxes, LookupCategory.Bird, 100, 100)!.Score);
        Assert.Equal(58, LookupCrops.PickBox(boxes, LookupCategory.Plant, 100, 100)!.Class);
        Assert.Equal(16, LookupCrops.PickBox(boxes, LookupCategory.Dog, 100, 100)!.Class);
        Assert.Equal(19, LookupCrops.PickBox(boxes, LookupCategory.Animal, 100, 100)!.Class);   // 动物：鸟、牛都算，取分数高的
        Assert.Null(LookupCrops.PickBox(boxes, LookupCategory.Cat, 100, 100));
        Assert.Null(LookupCrops.PickBox(boxes, LookupCategory.Landmark, 100, 100));
        // 正方形：长边 × 1.3，靠边时往里挪
        var (cx, cy, side) = LookupCrops.Square(100, 80, new ObjectBox(14, 1, 90, 0, 10, 20));
        Assert.Equal(26f, side, 3);
        Assert.Equal(87f, cx, 3);
        Assert.Equal(13f, cy, 3);
        Assert.Equal(80f, LookupCrops.Square(100, 80, new ObjectBox(14, 1, 0, 0, 90, 70)).Side, 3);   // 不超过短边
    }

    [Fact]
    public void Search_TagsMergedIntoResults()
    {
        static TimelinePhoto P(long id, string rel) => new(id, 0, rel, 1, 1, new DateTime(2026, 5, 1).Ticks, 100, 100, 1);
        static IReadOnlySet<long>? Tags(string term) => term == "柴犬" ? new HashSet<long> { 2 } : null;
        var f = PhotoSearch.Parse("柴犬", (IReadOnlyList<string>?)null, lookupSearch: Tags)!;
        Assert.False(f(P(1, "a.jpg")));
        Assert.True(f(P(2, "b.jpg")));
        Assert.True(f(P(3, "柴犬.jpg")));   // 文件名照常
        Assert.False(PhotoSearch.Parse("秋田犬", (IReadOnlyList<string>?)null, lookupSearch: Tags)!(P(2, "b.jpg")));
    }

    [Fact]
    public void Pending_HasPathAndCropFlag()
    {
        using var lib = new Library();
        long id = lib.Add("dog.jpg", Photo(0, 10));
        var p = Assert.Single(lib.Db.GetLookupPending(1, 1, 10));
        Assert.Equal(lib.Dir.File(@"lib\dog.jpg"), p.FullPath);
        Assert.True(p.CanCrop);
        Assert.Equal(id, lib.Db.GetLookupInput(id, 1)!.PhotoId);
        Assert.Null(lib.Db.GetLookupInput(id, 2));
    }
}
