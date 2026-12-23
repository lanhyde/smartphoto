using SmartPhoto.Core.Geo;

namespace SmartPhoto.Tests;

/// <summary>按行政区边界定地名（docs/design/place-boundaries.md）。</summary>
public sealed class PlaceBoundariesTests
{
    private static (double, double)[] Box(double lon0, double lat0, double lon1, double lat1) =>
        [(lon0, lat0), (lon1, lat0), (lon1, lat1), (lon0, lat1), (lon0, lat0)];

    [Fact]
    public void RegionOf_ConcaveMultipartAndHoles()
    {
        var b = PlaceBoundaries.FromRegions(
        [
            // 0：凹的（L 形）
            [[(0.0, 0.0), (2.0, 0.0), (2.0, 1.0), (1.0, 1.0), (1.0, 2.0), (0.0, 2.0), (0.0, 0.0)]],
            // 1：两块（岛）
            [Box(5, 5, 6, 6), Box(7, 5, 8, 6)],
            // 2：有洞的
            [Box(10, 10, 14, 14), Box(11, 11, 13, 13)],
            // 3：在洞里的另一个行政区
            [Box(11, 11, 13, 13)],
        ]);
        Assert.Equal(4, b.Count);
        Assert.Equal(0, b.RegionOf(0.5, 1.5));
        Assert.Equal(-1, b.RegionOf(1.5, 1.5));   // L 缺的那一角
        Assert.Equal(1, b.RegionOf(5.5, 5.5));
        Assert.Equal(1, b.RegionOf(5.5, 7.5));
        Assert.Equal(-1, b.RegionOf(5.5, 6.5));   // 两块中间
        Assert.Equal(2, b.RegionOf(10.5, 10.5));
        Assert.Equal(3, b.RegionOf(12, 12));      // 洞里不算 2
        Assert.Equal(-1, b.RegionOf(50, 50));
        Assert.Equal(-1, b.RegionOf(double.NaN, 1));
    }

    /// <summary>
    /// 0 松户市（139.90–139.97）、1 鎌谷市（139.97–140.05）、2 台东区（代表地点是 3 号「台東区」）、4 没有地点的行政区。
    /// </summary>
    private static PlaceGeocoder Geo() => PlaceGeocoder.FromPlaces(
        [
            (35.787, 139.903, "松戸", true, null, 0, false),
            (35.777, 140.000, "鎌ケ谷", true, null, 1, false),
            (35.712, 139.775, "上野", false, null, 2, false),
            (35.715, 139.785, "台東区", false, [["台東区", "Taito"], null!, ["東京都", "Tokyo"], ["日本"]], 2, true),
            (35.670, 139.770, "中央区", true, null, -1, false),
            (35.800, 139.700, "浮间", false, null, -1, false),
        ],
        PlaceBoundaries.FromRegions(
        [
            [Box(139.90, 35.75, 139.97, 35.82)],
            [Box(139.97, 35.75, 140.05, 35.82)],
            [Box(139.77, 35.70, 139.80, 35.73)],
            [Box(139.60, 35.60, 139.65, 35.65)],
        ]),
        [-1, -1, 3, -1]);

    private static string? Name(PlaceGeocoder g, double lat, double lon) => g.Lookup(lat, lon) is >= 0 and var i ? g.Names[i] : null;

    [Fact]
    public void Lookup_SeatInTheSameRegionWinsOverACloserOne()
    {
        var g = Geo();
        Assert.True(g.HasBoundaries);
        // 离鎌ケ谷的中心约 4 km、离松户的中心约 5.7 km，但在松户市里
        Assert.Equal("松戸", Name(g, 35.7976, 139.9646));
        Assert.Equal("鎌ケ谷", Name(g, 35.7976, 139.9750));
    }

    [Fact]
    public void Lookup_RegionRepresentativeIsUsedInsideTheRegionOnly()
    {
        var g = Geo();
        Assert.Equal("台東区", Name(g, 35.711, 139.776));   // 离「上野」更近，但行政区有代表地点
        Assert.Contains("Tokyo", g.Aliases(g.Lookup(35.711, 139.776)));
        // 出了边界：照旧（只代表行政区的地点不参加「最近的地点」）
        Assert.Equal("中央区", Name(g, 35.735, 139.785));
    }

    [Fact]
    public void Lookup_FallsBackToNearestSeatOutsideBoundariesOrInEmptyRegions()
    {
        var g = Geo();
        Assert.Equal("中央区", Name(g, 35.66, 139.76));     // 不在边界里
        Assert.Equal("中央区", Name(g, 35.62, 139.62));     // 行政区里没有地点：照旧（25 km 内最近的行政中心）
        Assert.Null(Name(g, 0, 0));
    }

    [Fact]
    public void Lookup_WithoutBoundariesIsTheOldRule()
    {
        var g = PlaceGeocoder.FromPlaces(
        [
            (35.787, 139.903, "松戸", true, null),
            (35.777, 140.000, "鎌ケ谷", true, null),
        ]);
        Assert.False(g.HasBoundaries);
        Assert.Equal("鎌ケ谷", Name(g, 35.7976, 139.9646));
    }
}
