using SmartPhoto.Core;
using SmartPhoto.Core.Geo;
using SmartPhoto.Core.Timeline;

namespace SmartPhoto.Tests;

public sealed class PlaceGeocoderTests
{
    private static readonly PlaceGeocoder s_geo = PlaceGeocoder.FromPlaces(
    [
        (35.780, 139.901, "松户市", true),     // 行政中心
        (35.753, 139.822, "小菅", false),      // 街区级小地名
        (35.690, 139.692, "东京", true),
        (0.5, 179.9, "东侧", false),           // 180° 经线两边
    ]);

    private static string? Name(double lat, double lon) => s_geo.Lookup(lat, lon) is >= 0 and var i ? s_geo.Names[i] : null;

    [Fact]
    public void PrefersAdministrativeSeat_OverCloserSmallPlace()
    {
        // 离「小菅」只有几百米，但 25 km 内有行政中心：取最近的行政中心（松户市约 8 km，东京约 13 km）
        Assert.Equal("松户市", Name(35.751, 139.818));
    }

    [Fact]
    public void NearestSeatWins()
    {
        Assert.Equal("松户市", Name(35.787, 139.903));
        Assert.Equal("东京", Name(35.70, 139.70));
    }

    [Fact]
    public void FallsBackToAnyPlace_WhenNoSeatNearby() =>
        Assert.Equal("东侧", Name(0.5, -179.95));   // 跨 180° 经线也能找到

    [Fact]
    public void ReturnsNone_FarFromEverything_OrInvalid()
    {
        Assert.Null(Name(10, 150));       // 太平洋上
        Assert.Null(Name(0, 0));          // 没定位成功的默认值
        Assert.Null(Name(double.NaN, 1));
        Assert.Null(Name(91, 0));
    }

    [Fact]
    public void TimelineIndex_TopPlaces_AndSearchByPlace()
    {
        static TimelinePhoto P(long id, int place) =>
            new(id, 0, $"p{id}.jpg", 1, 1, new DateTime(2024, 5, 3).Ticks - id, 10, 10, 1, PlaceId: place);
        var names = new[] { "松户市", "东京" };
        var tl = TimelineIndex.FromPhotos([], [P(1, 1), P(2, 0), P(3, 1), P(4, -1)], names);

        Assert.Equal(["东京", "松户市"], tl.TopPlaces(0, 4, 2));
        Assert.Equal(["东京"], tl.TopPlaces(0, 4, 1));
        Assert.Equal("松户市", tl.PlaceOf(tl.Photos[1]));
        Assert.Null(tl.PlaceOf(tl.Photos[3]));

        var f = PhotoSearch.Parse("松户", tl.PlaceNames)!;
        Assert.Equal([2L], tl.Photos.Where(f).Select(p => p.Id));
    }

    /// <summary>仓库里生成好的真实数据（tools/geodata/build_places.py）能读，几个常见地点查得对。</summary>
    [Fact]
    public void BundledData_LoadsAndResolvesKnownPlaces()
    {
        var path = FindRepoFile(Path.Combine("Assets", "geo", "places.bin.gz"));
        var geo = PlaceGeocoder.TryLoad(path);
        Assert.NotNull(geo);
        string? N(double lat, double lon) => geo!.Lookup(lat, lon) is >= 0 and var i ? geo.Names[i] : null;

        Assert.Equal("上海", N(31.230, 121.473));
        Assert.Equal("北京", N(39.904, 116.407));
        Assert.Equal("巴黎", N(48.857, 2.352));
        Assert.StartsWith("松戸", N(35.787, 139.903));
        Assert.Null(N(30.0, -40.0));   // 大西洋中间
    }

    /// <summary>版本 3 的真实数据：地点带自己的各种写法和上级（docs/design/place-names.md）。</summary>
    [Fact]
    public void BundledData_HasAliasesAndParentRegions()
    {
        var geo = PlaceGeocoder.TryLoad(FindRepoFile(Path.Combine("Assets", "geo", "places.bin.gz")))!;
        IReadOnlyList<string> A(double lat, double lon) => geo.Aliases(geo.Lookup(lat, lon));

        var katsushika = A(35.7436, 139.8475);
        Assert.Equal("葛飾区", katsushika[0]);   // 第一个是显示名
        foreach (var w in new[] { "Katsushika", "东京都", "東京", "Tokyo", "とうきょうと", "日本", "Japan" }) Assert.Contains(w, katsushika);
        var kamagaya = A(35.7767, 140.0008);
        foreach (var w in new[] { "鎌ケ谷市", "かまがやし", "千叶县", "千葉県", "Chiba" }) Assert.Contains(w, kamagaya);
        var yokohama = A(35.4437, 139.6380);
        foreach (var w in new[] { "横浜", "Yokohama", "神奈川县" }) Assert.Contains(w, yokohama);
        var shenyang = A(41.7922, 123.4328);
        foreach (var w in new[] { "Shenyang", "辽宁省", "中国", "China" }) Assert.Contains(w, shenyang);
        Assert.Equal(katsushika.Count, katsushika.Distinct().Count());
        Assert.Empty(geo.Aliases(-1));
    }

    /// <summary>版本 4 + 边界数据：按行政区定地名（docs/design/place-boundaries.md）。</summary>
    [Fact]
    public void BundledData_UsesMunicipalityBoundaries()
    {
        var geo = PlaceGeocoder.TryLoad(FindRepoFile(Path.Combine("Assets", "geo", "places.bin.gz")))!;
        Assert.True(geo.HasBoundaries);
        string? N(double lat, double lon) => geo.Lookup(lat, lon) is >= 0 and var i ? geo.Names[i] : null;

        Assert.StartsWith("松戸", N(35.7976, 139.9646));   // 离鎌ケ谷的中心更近，但在松户市里
        Assert.StartsWith("鎌ケ谷", N(35.7767, 140.0008));
        Assert.Equal("葛飾区", N(35.7436, 139.8475));
        Assert.Equal("台東区", N(35.7126, 139.7800));        // 区里没有行政中心：用区自己的名字
        Assert.Equal("新宿区", N(35.6938, 139.7034));        // 东京 23 区一律用区名（首都的点在新宿区里）
        Assert.Equal("横滨市", N(35.4660, 139.6220));        // 政令市的区合成市
        Assert.Equal("沈阳市", N(41.8000, 123.4300));
        Assert.Equal("巴黎", N(48.857, 2.352));              // 没有边界的国家：照旧
        var taito = geo.Aliases(geo.Lookup(35.7126, 139.7800));
        Assert.Contains("東京都", taito);
        Assert.Contains("日本", taito);
    }

    /// <summary>显示名的规则（build_places.py）：行政中心放在街区上时用市町村名；日本的地点不用只有假名的名字。</summary>
    [Fact]
    public void BundledData_DisplayNamesAreMunicipalityNamesInKanji()
    {
        var geo = PlaceGeocoder.TryLoad(FindRepoFile(Path.Combine("Assets", "geo", "places.bin.gz")))!;
        string? N(double lat, double lon) => geo.Lookup(lat, lon) is >= 0 and var i ? geo.Names[i] : null;

        Assert.Contains(N(35.7219, 139.9311), new[] { "市川", "市川市" });   // 以前是 GeoNames 里错的「川」
        Assert.Equal("調布市", N(35.6506, 139.5407));                         // 以前是街区名「調布ヶ丘」
        Assert.StartsWith("宇都宮", N(36.5551, 139.8828));                    // 以前是「うつのみや」
        Assert.StartsWith("山口", N(34.1785, 131.4737));                      // 以前是「やまぐち」
    }

    [Fact]
    public void Aliases_DisplayNameFirstThenAllLevelsWithoutDuplicates()
    {
        var geo = PlaceGeocoder.FromPlaces(
        [
            (35.74, 139.85, "葛飾区", true, [["葛飾区", "Katsushika"], null!, ["東京都", "Tokyo"], ["日本", "Japan"]]),
            (35.67, 139.77, "中央区", true, [["Chuo"], null!, ["東京都", "Tokyo"], ["日本", "Japan"]]),
            (35.61, 140.12, "中央区", true, [["Chuo"], null!, ["千葉県"], ["日本"]]),
            (31.23, 121.47, "上海", true, null),
        ]);
        Assert.Equal(["葛飾区", "Katsushika", "東京都", "Tokyo", "日本", "Japan"], geo.Aliases(0));
        Assert.Contains("東京都", geo.Aliases(1));
        Assert.Contains("千葉県", geo.Aliases(2));   // 同名的地点各有各的上级
        Assert.Equal(["上海"], geo.Aliases(3));
        Assert.Equal(4, geo.Count);
        Assert.Equal("中央区", geo.Names[2]);
    }

    [Fact]
    public void TopPlaces_SameNameAtDifferentPlacesCountsOnce()
    {
        static TimelinePhoto P(long id, int place) =>
            new(id, 0, $"p{id}.jpg", 1, 1, new DateTime(2024, 5, 3).Ticks - id, 10, 10, 1, PlaceId: place);
        var tl = TimelineIndex.FromPhotos([], [P(1, 0), P(2, 2), P(3, 1), P(4, 0)], ["中央区", "松户市", "中央区"]);
        Assert.Equal(["中央区", "松户市"], tl.TopPlaces(0, 4, 3));
    }

    [Fact]
    public void Fold_SimplifiedTraditionalAndJapaneseAreTheSame()
    {
        Assert.Equal(PlaceSearch.Fold("我孙子"), PlaceSearch.Fold("我孫子"));   // 表里没有，Windows 的繁 → 简
        Assert.Equal(PlaceSearch.Fold("千叶县"), PlaceSearch.Fold("千葉縣"));
        Assert.Equal(PlaceSearch.Fold("千叶县"), PlaceSearch.Fold("千葉県"));   // 日文新字体：表
        Assert.Equal(PlaceSearch.Fold("沈阳"), PlaceSearch.Fold("瀋陽"));       // 表先换（Windows 会换成「渖」）
        Assert.Equal(PlaceSearch.Fold("横滨"), PlaceSearch.Fold("横浜"));
        Assert.Equal(PlaceSearch.Fold("葛饰"), PlaceSearch.Fold("葛飾"));
        Assert.Equal("katsushika", PlaceSearch.Fold("Katsushika"));
        Assert.Equal(PlaceSearch.Fold("鎌ケ谷"), PlaceSearch.Fold("鎌ヶ谷"));   // 小ヶ读作ケ
        Assert.Equal(PlaceSearch.Fold("霞ケ関"), PlaceSearch.Fold("霞ヶ関"));
        Assert.Equal(PlaceSearch.Fold("一カ所"), PlaceSearch.Fold("一ヵ所"));
    }

    // ---------------- 按地名搜索：各种写法和上级（docs/design/place-names.md 第 2 步） ----------------

    private static (TimelineIndex Timeline, List<string> SceneCalls) AliasTimeline()
    {
        var geo = PlaceGeocoder.FromPlaces(
        [
            (35.74, 139.85, "葛飾区", true, [["葛飾区", "Katsushika", "かつしかく"], null!, ["东京都", "東京", "Tokyo"], ["日本", "Japan"]]),
            (35.78, 140.00, "鎌ケ谷", true, [["鎌ケ谷市", "Kamagaya"], null!, ["千叶县", "千葉県", "Chiba"], ["日本", "Japan"]]),
            (41.79, 123.43, "沈阳市", true, [["沈阳市", "Shenyang"], null!, ["辽宁省", "Liaoning"], ["中国", "China"]]),
            (31.23, 121.47, "上海", true, [["上海", "Shanghai"], null!, null!, ["中国", "China"]]),   // 没有照片
        ]);
        static TimelinePhoto P(long id, int place) =>
            new(id, 0, $"p{id}.jpg", 1, 1, new DateTime(2024, 5, 3).Ticks - id, 10, 10, 1, PlaceId: place);
        return (TimelineIndex.FromPhotos([], [P(1, 0), P(2, 1), P(3, 2), P(4, -1)], geo.Names), []);
    }

    private static long[] Find(string query)
    {
        var (tl, _) = AliasTimeline();
        var f = PhotoSearch.Parse(query, tl.Places)!;
        return [.. tl.Photos.Where(f).Select(p => p.Id).Order()];
    }

    [Fact]
    public void Search_AnySpellingOfThePlaceOrItsParents()
    {
        Assert.Equal([1L], Find("东京"));
        Assert.Equal([1L], Find("東京"));
        Assert.Equal([1L], Find("tokyo"));
        Assert.Equal([1L], Find("葛饰"));         // 简体：归一
        Assert.Equal([1L], Find("カツシカ"));     // 片假名当平假名
        Assert.Equal([2L], Find("千叶"));
        Assert.Equal([2L], Find("千葉縣"));       // 繁体：归一
        Assert.Equal([2L], Find("鎌ヶ谷"));       // 小ヶ
        Assert.Equal([1L, 2L], Find("日本"));
        Assert.Equal([1L, 2L], Find("Japan"));
        Assert.Equal([3L], Find("中国"));         // 上海没有照片
        Assert.Equal([3L], Find("瀋陽"));
        Assert.Empty(Find("大阪"));
    }

    [Fact]
    public void Search_SingleCharacterOnlyMatchesWholeSpellingsOrTheDisplayName()
    {
        Assert.Empty(Find("日"));             // 不然在日本拍的全部算进来
        Assert.Equal([3L], Find("沈"));       // 显示名里有：和以前一样
    }

    [Fact]
    public void Search_ExactSpellingSkipsSceneSearch()
    {
        var (tl, _) = AliasTimeline();
        var calls = new List<string>();
        IReadOnlySet<long>? Scene(string t) { calls.Add(t); return new HashSet<long>(); }
        PhotoSearch.Parse("Tokyo", tl.Places, sceneSearch: Scene);
        PhotoSearch.Parse("日本", tl.Places, sceneSearch: Scene);
        PhotoSearch.Parse("上海", tl.Places, sceneSearch: Scene);   // 图库里没有在上海拍的：照常按内容找
        PhotoSearch.Parse("东京塔", tl.Places, sceneSearch: Scene);
        Assert.Equal(["上海", "东京塔"], calls);
    }

    // ---------------- 按界面语言显示（docs/design/place-name-languages.md） ----------------

    /// <summary>手写一份版本 5 的数据：places 是 (显示名, 罗马字名)；langs 是 语言 → [(地点下标, 名字)]。</summary>
    private static MemoryStream Version5(IReadOnlyList<(string Name, string? Romanized)> places,
        IReadOnlyList<(string Lang, (int Place, string Name)[] Names)> langs)
    {
        var strings = new List<string>();
        int Sid(string s) { int i = strings.IndexOf(s); if (i < 0) { i = strings.Count; strings.Add(s); } return i; }
        var nameIds = places.Select(p => Sid(p.Name)).ToArray();
        var romIds = places.Select(p => p.Romanized is { } r ? Sid(r) : -1).ToArray();
        var langIds = langs.Select(l => l.Names.Select(x => (x.Place, Sid(x.Name))).ToArray()).ToArray();
        var ms = new MemoryStream();
        using (var gz = new System.IO.Compression.GZipStream(ms, System.IO.Compression.CompressionLevel.Fastest, leaveOpen: true))
        using (var w = new BinaryWriter(gz))
        {
            w.Write(5);
            w.Write(places.Count);
            for (int i = 0; i < places.Count; i++)
            {
                w.Write(35f + i); w.Write(139f); w.Write(nameIds[i]); w.Write((byte)1);
                for (int k = 0; k < PlaceGeocoder.AliasLevels; k++) w.Write(-1);
                w.Write(-1);   // 行政区
            }
            w.Write(strings.Count);
            foreach (var s in strings) w.Write(s);
            w.Write(0);        // 写法组
            w.Write(0);        // 行政区
            foreach (var r in romIds) w.Write(r);
            w.Write(langs.Count);
            for (int l = 0; l < langs.Count; l++)
            {
                w.Write(langs[l].Lang);
                w.Write(langIds[l].Length);
                int prev = 0;
                foreach (var (place, sid) in langIds[l]) { w.Write(place - prev); w.Write(sid); prev = place; }
            }
        }
        ms.Position = 0;
        return ms;
    }

    [Fact]
    public void Version5_NamesFollowTheLanguageWithFallbacks()
    {
        IReadOnlyList<(string, string?)> places = [("葛飾区", "Katsushika-ku"), ("沈阳市", "Shenyang"), ("川根本町", null), ("Paris", null)];
        IReadOnlyList<(string, (int, string)[])> langs =
        [
            ("zh-Hant", [(1, "瀋陽市")]),
            ("ja", [(1, "瀋陽市"), (3, "パリ")]),
            ("en", []),
            ("ru", [(0, "Кацусика"), (1, "Шэньян"), (3, "Париж")]),
            ("ko", [(1, "선양")]),
        ];
        string[] Names(string lang) => [.. PlaceGeocoder.Load(Version5(places, langs), language: lang).Names];

        Assert.Equal(["葛飾区", "沈阳市", "川根本町", "Paris"], Names("zh-Hans"));          // 和以前一样
        Assert.Equal(["葛飾区", "沈阳市", "川根本町", "Paris"], Names("qps"));              // 假语言也用中文
        Assert.Equal(["葛飾区", "瀋陽市", "川根本町", "Paris"], Names("zh-Hant"));
        Assert.Equal(["葛飾区", "瀋陽市", "川根本町", "パリ"], Names("ja"));
        Assert.Equal(["Katsushika-ku", "Shenyang", "川根本町", "Paris"], Names("en"));      // 没有罗马字名的退回显示名
        Assert.Equal(["Кацусика", "Шэньян", "川根本町", "Париж"], Names("ru"));
        Assert.Equal(["Katsushika-ku", "선양", "川根本町", "Paris"], Names("ko"));
        Assert.Equal(["Katsushika-ku", "Shenyang", "川根本町", "Paris"], Names("de"));      // 表里没有这种语言：罗马字名
        using (SmartPhoto.Core.Localization.Loc.Scope("ru")) Assert.Equal("Шэньян", PlaceGeocoder.Load(Version5(places, langs)).Names[1]);   // 默认用界面语言
    }

    /// <summary>仓库里的真实数据：各界面语言的名字（build_places.py 版本 5）。</summary>
    [Fact]
    public void BundledData_NamesInEachUiLanguage()
    {
        var path = FindRepoFile(Path.Combine("Assets", "geo", "places.bin.gz"));
        var geo = new Dictionary<string, PlaceGeocoder>();
        string? N(string lang, double lat, double lon)
        {
            if (!geo.TryGetValue(lang, out var g)) geo[lang] = g = PlaceGeocoder.TryLoad(path, lang)!;
            return g.Lookup(lat, lon) is >= 0 and var i ? g.Names[i] : null;
        }
        const double ShenyangLat = 41.8000, ShenyangLon = 123.4300;

        Assert.Equal("沈阳市", N("zh-Hans", ShenyangLat, ShenyangLon));
        Assert.Equal("Shenyang", N("en", ShenyangLat, ShenyangLon));
        Assert.Equal("Шэньян", N("ru", ShenyangLat, ShenyangLon));
        Assert.Equal("선양", N("ko", ShenyangLat, ShenyangLon));
        Assert.Equal("Thẩm Dương", N("vi", ShenyangLat, ShenyangLon));
        Assert.Equal("瀋陽市", N("ja", ShenyangLat, ShenyangLon));
        Assert.StartsWith("沈陽", N("zh-Hant", ShenyangLat, ShenyangLon));     // 简 → 繁
        Assert.Equal("葛飾区", N("ja", 35.7436, 139.8475));
        Assert.StartsWith("Katsushika", N("en", 35.7436, 139.8475));
        Assert.Equal("Paris", N("fr", 48.857, 2.352));
        Assert.Equal("Parigi", N("it", 48.857, 2.352));
        Assert.Equal("Париж", N("ru", 48.857, 2.352));
        Assert.Equal("Kawanehon", N("en", 35.1600, 138.1100));               // 只有 N03 名字的町：Windows 的读音转罗马字
        Assert.Equal("Kawanehon", N("de", 35.1600, 138.1100));
        Assert.Equal("川根本町", N("zh-Hans", 35.1600, 138.1100));

        // 英语界面里几乎没有汉字的地名（GeoNames 和读音都没有罗马字的才留着）
        var en = geo["en"];
        int cjk = en.Names.Count(n => n.Any(c => c is >= '\u3040' and <= '\u9fff' or >= '\uac00' and <= '\ud7af'));
        Assert.True(cjk < 50, $"{cjk} CJK names in English");
    }

    /// <summary>搜索也认新语言的写法：俄语、韩语、德语里东京的叫法都能找到葛飾区。</summary>
    [Fact]
    public void BundledData_NewLanguageSpellingsAreSearchable()
    {
        var geo = PlaceGeocoder.TryLoad(FindRepoFile(Path.Combine("Assets", "geo", "places.bin.gz")), "zh-Hans")!;
        var katsushika = geo.FoldedAliases(geo.Lookup(35.7436, 139.8475));
        foreach (var w in new[] { "Токио", "도쿄", "Tokio", "Япония", "Giappone" })
            Assert.Contains(katsushika, a => a.Contains(PlaceSearch.Fold(w)));   // 搜索看「包含」：도쿄 → 도쿄도
        var kawane = geo.FoldedAliases(geo.Lookup(35.1600, 138.1100));
        Assert.Contains(PlaceSearch.Fold("Kawanehon"), kawane);
    }

    private static string FindRepoFile(string relative)
    {
        for (var dir = new DirectoryInfo(AppContext.BaseDirectory); dir is not null; dir = dir.Parent)
        {
            var candidate = Path.Combine(dir.FullName, relative);
            if (File.Exists(candidate)) return candidate;
        }
        throw new FileNotFoundException(relative);
    }
}
