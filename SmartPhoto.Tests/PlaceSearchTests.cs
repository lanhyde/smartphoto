using SmartPhoto.Core.Geo;

namespace SmartPhoto.Tests;

/// <summary>「调整位置」里的地名搜索和坐标解析（docs/design/date-location.md 3.4）。</summary>
public sealed class PlaceSearchTests
{
    private static readonly PlaceSearch s_small = PlaceSearch.FromPlaces(
    [
        (["东京", "Tokyo", "東京", "とうきょう"], "JP", 35.69, 139.69),
        (["京都市", "Kyoto", "京都", "きょうと"], "JP", 35.02, 135.76),
        (["松户市", "Matsudo", "松戸市", "まつどし"], "JP", 35.78, 139.90),
        (["São Paulo", "Sao Paulo", "圣保罗"], "BR", -23.55, -46.63),
        (["京都郡", "Miyako"], "JP", 33.7, 130.98),
        (["New York", "纽约"], "US", 40.71, -74.0),
    ]);

    [Theory]
    [InlineData("松戸", "松户市")]
    [InlineData("松户", "松户市")]
    [InlineData("松戶", "松户市")]
    [InlineData("マツド", "松户市")]
    [InlineData("matsudo", "松户市")]
    [InlineData("ＭＡＴＳＵＤＯ", "松户市")]
    [InlineData("東京", "东京")]
    [InlineData("sao paulo", "São Paulo")]
    [InlineData("são", "São Paulo")]
    [InlineData("newyork", "New York")]
    [InlineData("紐約", "New York")]
    public void FindsAcrossScriptsAndVariants(string query, string expected)
    {
        var r = s_small.Search(query);
        Assert.NotEmpty(r);
        Assert.Equal(expected, r[0].Place.Name);
    }

    [Fact]
    public void ExactMatchRanksFirst_ThenByPopulationOrder()
    {
        // 「京都」：京都市有一个写法正好是「京都」，排在前面；京都郡只是前缀匹配
        var r = s_small.Search("京都");
        Assert.Equal(["京都市", "京都郡"], r.Select(m => m.Place.Name));
        Assert.Equal("京都", r[0].MatchedName);
        // 「m」：都是前缀匹配（Matsudo、Miyako），按原来的顺序（人口）
        Assert.Equal(["松户市", "京都郡"], s_small.Search("m").Select(m => m.Place.Name));
    }

    [Fact]
    public void EmptyOrNoMatch()
    {
        Assert.Empty(s_small.Search(""));
        Assert.Empty(s_small.Search("   "));
        Assert.Empty(s_small.Search("札幌"));
        Assert.Single(s_small.Search("京", max: 1));
    }

    /// <summary>仓库里生成好的真实索引（tools/geodata/build_search.py）：常见的写法都排第一。</summary>
    [Theory]
    [InlineData("成都", "CN")]
    [InlineData("松户", "JP")]
    [InlineData("松戸", "JP")]
    [InlineData("横浜", "JP")]
    [InlineData("广岛", "JP")]
    [InlineData("広島", "JP")]
    [InlineData("Kyoto", "JP")]
    [InlineData("悉尼", "AU")]
    [InlineData("Sydney", "AU")]
    [InlineData("上海", "CN")]
    [InlineData("罗马", "IT")]
    public void BundledIndex_FindsKnownPlacesFirst(string query, string country)
    {
        var r = Bundled.Value.Search(query);
        Assert.NotEmpty(r);
        Assert.Equal(country, r[0].Place.CountryCode);
    }

    [Fact]
    public void BundledIndex_MatsudoCoordinates()
    {
        var p = Bundled.Value.Search("松户")[0].Place;
        Assert.InRange(p.Latitude, 35.7, 35.85);
        Assert.InRange(p.Longitude, 139.85, 139.95);
        Assert.True(Bundled.Value.Count > 50_000);
    }

    private static readonly Lazy<PlaceSearch> Bundled = new(() =>
    {
        for (var dir = new DirectoryInfo(AppContext.BaseDirectory); dir is not null; dir = dir.Parent)
        {
            var candidate = Path.Combine(dir.FullName, "Assets", "geo", "search.bin.gz");
            if (File.Exists(candidate)) return PlaceSearch.TryLoad(candidate) ?? throw new InvalidDataException(candidate);
        }
        throw new FileNotFoundException("search.bin.gz");
    });

    // ---------------- 坐标 ----------------

    [Theory]
    [InlineData("35.7796, 139.9036", 35.7796, 139.9036)]
    [InlineData("35.7796,139.9036", 35.7796, 139.9036)]
    [InlineData("35.7796 139.9036", 35.7796, 139.9036)]
    [InlineData("-33.8688, 151.2093", -33.8688, 151.2093)]
    [InlineData("40.7128, -74.0060", 40.7128, -74.006)]
    [InlineData("35.7796N 139.9036E", 35.7796, 139.9036)]
    [InlineData("35.7796 N, 139.9036 E", 35.7796, 139.9036)]
    [InlineData("N35.7796 E139.9036", 35.7796, 139.9036)]
    [InlineData("33.8688° S, 151.2093° E", -33.8688, 151.2093)]
    [InlineData("139.9036E 35.7796N", 35.7796, 139.9036)]   // 写了方向就按方向，不管先后
    [InlineData("35°46'46.6\"N 139°54'13.0\"E", 35.779611, 139.903611)]
    [InlineData("35°46′46.6″N 139°54′13.0″E", 35.779611, 139.903611)]
    [InlineData("北纬35度46分46.6秒 东经139度54分13.0秒", 35.779611, 139.903611)]
    [InlineData("34°03'S 18°25'E", -34.05, 18.416667)]
    [InlineData("３５．７７９６，１３９．９０３６", 35.7796, 139.9036)]
    public void ParsesCoordinates(string text, double lat, double lon)
    {
        Assert.True(CoordinateParser.TryParse(text, out var a, out var b));
        Assert.Equal(lat, a, 5);
        Assert.Equal(lon, b, 5);
    }

    [Theory]
    [InlineData("")]
    [InlineData("松户")]
    [InlineData("35.7796")]
    [InlineData("95.0, 139.9")]           // 纬度超出范围
    [InlineData("35.0, 190.0")]
    [InlineData("35.1, 139.2, 12")]       // 三个数
    [InlineData("35.7N 139.9N")]          // 两个都是纬度
    [InlineData("35°61'N 139°54'E")]      // 61 分
    [InlineData("0, 0")]                  // 没定位成功的默认值
    [InlineData("35.7 abc 139.9")]
    public void RejectsNonCoordinates(string text)
    {
        Assert.False(CoordinateParser.TryParse(text, out _, out _));
    }
}
