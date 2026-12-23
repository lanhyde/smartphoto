using SmartPhoto.Core.Memories;

namespace SmartPhoto.Tests;

/// <summary>找回忆（docs/design/memories.md 第 3 节）。</summary>
public sealed class MemoryFinderTests
{
    private static readonly GeoPoint Home = new(35.79, 139.90);       // 松户附近
    private static readonly GeoPoint Kyoto = new(35.01, 135.77);      // 离家约 370 km
    private static readonly DateTime Today = new(2026, 12, 1);

    private long _nextId = 1;

    /// <summary>从 start 开始每隔 step 一张，共 n 张。</summary>
    private List<MemoryPhoto> Burst(DateTime start, int n, TimeSpan step, GeoPoint? at = null, string? place = null, bool realTime = true)
    {
        var list = new List<MemoryPhoto>();
        for (int i = 0; i < n; i++)
            list.Add(new MemoryPhoto(_nextId++, start + step * i, realTime, at?.Lat, at?.Lon, place));
        return list;
    }

    private static readonly TimeSpan Minute = TimeSpan.FromMinutes(1);

    // ---------------- 事件 ----------------

    [Fact]
    public void Events_SplitOnThreeHourGap_AndNeedFifteen()
    {
        var photos = new List<MemoryPhoto>();
        photos.AddRange(Burst(new(2018, 11, 3, 10, 0, 0), 20, Minute, place: "宿迁市"));
        photos.AddRange(Burst(new(2018, 11, 3, 13, 30, 0), 14, Minute));   // 隔了 3 小时多，只有 14 张：不算
        photos.AddRange(Burst(new(2018, 11, 4, 9, 0, 0), 16, TimeSpan.FromMinutes(10)));   // 10 分钟一张也连着

        var events = MemoryFinder.Find(photos, Today, home: Home).Where(m => m.Kind == MemoryKind.Event).ToList();
        Assert.Equal(2, events.Count);
        Assert.Equal("event:2018-11-04T09:00", events[0].Id);   // 新的在前
        Assert.Equal("2018年11月4日", events[0].Title);          // 没有地名只有日期
        Assert.Equal("宿迁市 · 2018年11月3日", events[1].Title);
        Assert.Equal(20, events[1].CandidateIds.Count);
    }

    [Fact]
    public void Events_AcrossMidnight_AreOne()
    {
        var photos = Burst(new(2019, 12, 31, 23, 0, 0), 30, TimeSpan.FromMinutes(5));   // 23:00 到次日 01:25
        var e = Assert.Single(MemoryFinder.Find(photos, Today, home: Home), m => m.Kind == MemoryKind.Event);
        Assert.Equal("2019年12月31日–2020年1月1日", e.Title);
    }

    [Fact]
    public void OnlyRealCaptureTimes_NoVideosNoScreenshots()
    {
        var photos = new List<MemoryPhoto>();
        photos.AddRange(Burst(new(2018, 5, 1, 10, 0, 0), 30, Minute, realTime: false));   // 文件修改时间：一批复制的
        photos.AddRange(Burst(new(2018, 6, 1, 10, 0, 0), 30, Minute).Select(p => p with { IsScreenshot = true }));
        photos.AddRange(Burst(new(2018, 7, 1, 10, 0, 0), 30, Minute).Select(p => p with { IsVideo = true }));
        Assert.Empty(MemoryFinder.Find(photos, Today, home: Home));
    }

    // ---------------- 旅行 ----------------

    [Fact]
    public void Trip_JoinsAwayDays_IncludesUnlocatedPhotos_ExcludesHomePhotos()
    {
        var photos = new List<MemoryPhoto>();
        photos.AddRange(Burst(new(2019, 4, 5, 7, 0, 0), 5, Minute, Home));                    // 出发前在家
        photos.AddRange(Burst(new(2019, 4, 5, 14, 0, 0), 10, Minute, Kyoto, "京都"));
        photos.AddRange(Burst(new(2019, 4, 6, 10, 0, 0), 25, Minute));                       // 没有位置
        photos.AddRange(Burst(new(2019, 4, 7, 10, 0, 0), 10, Minute, Kyoto, "京都"));         // 相隔 2 天（中间那天没有位置）还算这一趟
        photos.AddRange(Burst(new(2019, 4, 20, 10, 0, 0), 3, Minute, Kyoto, "京都"));         // 隔太久：另一趟（只有 1 天 3 张，不够）

        var all = MemoryFinder.Find(photos, Today, home: Home);
        var trip = Assert.Single(all, m => m.Kind == MemoryKind.Trip);
        Assert.Equal("trip:2019-04-05..2019-04-07", trip.Id);
        Assert.Equal("京都之旅 · 2019年4月5日–7日", trip.Title);
        Assert.Equal(45, trip.CandidateIds.Count);                 // 10 + 25 + 10，不含在家的 5 张
        Assert.DoesNotContain(all, m => m.Kind == MemoryKind.Event && m.Start.Date == new DateTime(2019, 4, 6));   // 旅行里的日子不再出事件
    }

    [Fact]
    public void Trip_HomeDayInBetween_Splits()
    {
        var photos = new List<MemoryPhoto>();
        photos.AddRange(Burst(new(2019, 4, 5, 10, 0, 0), 20, Minute, Kyoto, "京都"));
        photos.AddRange(Burst(new(2019, 4, 6, 10, 0, 0), 20, Minute, Kyoto, "京都"));
        photos.AddRange(Burst(new(2019, 4, 7, 10, 0, 0), 3, Minute, Home));    // 中间回了家
        photos.AddRange(Burst(new(2019, 4, 8, 10, 0, 0), 20, Minute, Kyoto, "京都"));
        photos.AddRange(Burst(new(2019, 4, 9, 10, 0, 0), 20, Minute, Kyoto, "京都"));

        var trips = MemoryFinder.Find(photos, Today, home: Home).Where(m => m.Kind == MemoryKind.Trip).Select(m => m.Id).ToList();
        Assert.Equal(["trip:2019-04-08..2019-04-09", "trip:2019-04-05..2019-04-06"], trips);
    }

    [Fact]
    public void Trip_TwoDaysButFewPhotos_IsNotATrip()
    {
        var photos = new List<MemoryPhoto>();
        photos.AddRange(Burst(new(2021, 1, 8, 10, 0, 0), 3, Minute, Kyoto, "宗像"));
        photos.AddRange(Burst(new(2021, 1, 10, 10, 0, 0), 3, Minute, Kyoto, "宗像"));   // 3 天 6 张：放不成一段
        Assert.DoesNotContain(MemoryFinder.Find(photos, Today, home: Home), m => m.Kind == MemoryKind.Trip);
        photos.AddRange(Burst(new(2021, 1, 9, 10, 0, 0), 6, Minute));                  // 加到 12 张：算
        Assert.Contains(MemoryFinder.Find(photos, Today, home: Home), m => m.Kind == MemoryKind.Trip);
    }

    [Fact]
    public void NoPlaceName_FallsBackToNearbyCity()
    {
        var chengdu = new GeoPoint(30.7, 103.4);   // 30 km 内没有地名
        var photos = Burst(new(2019, 4, 5, 10, 0, 0), 40, Minute, chengdu);
        GeoPoint? asked = null;
        var m = Assert.Single(MemoryFinder.Find(photos, Today, home: Home, nearbyPlace: (p, km) => { asked = p; return km >= 100 ? "成都" : null; }),
            x => x.Kind == MemoryKind.Trip);
        Assert.Equal("成都附近之旅 · 2019年4月5日", m.Title);
        Assert.True(asked!.Value.KmTo(chengdu) < 1);
        // 不给查找函数：只有日期
        Assert.Equal("旅行 · 2019年4月5日", Assert.Single(MemoryFinder.Find(photos, Today, home: Home), x => x.Kind == MemoryKind.Trip).Title);
    }

    [Fact]
    public void Geocoder_LookupNear_PrefersCityWithinRadius()
    {
        var geo = Core.Geo.PlaceGeocoder.FromPlaces([(30.66, 104.06, "成都", true), (31.20, 103.70, "小地方", false)]);
        Assert.Equal(-1, geo.Lookup(30.7, 103.4));                                          // 30 km 内什么都没有
        Assert.Equal("成都", geo.Names[geo.LookupNear(30.7, 103.4, 100)]);                    // 65 km 的城市优先于 60 km 的小地方
        Assert.Equal(-1, geo.LookupNear(30.7, 103.4, 40));
    }

    [Fact]
    public void Month_ThatIsMostlyOneEvent_IsSkipped()
    {
        var photos = new List<MemoryPhoto>();
        photos.AddRange(Burst(new(2020, 10, 25, 10, 0, 0), 60, Minute));             // 整个月就是这一天
        photos.AddRange(Burst(new(2020, 10, 3, 10, 0, 0), 5, TimeSpan.FromHours(5)));
        var all = MemoryFinder.Find(photos, Today, home: Home);
        Assert.Contains(all, m => m.Kind == MemoryKind.Event);
        Assert.DoesNotContain(all, m => m.Kind == MemoryKind.Month);                // 60 / 65 > 80%
        photos.AddRange(Burst(new(2020, 10, 12, 10, 0, 0), 15, TimeSpan.FromHours(5)));
        Assert.Contains(MemoryFinder.Find(photos, Today, home: Home), m => m.Kind == MemoryKind.Month);   // 60 / 80 = 75%
    }

    [Fact]
    public void Home_IsMostCommonCell_AndNeedsEnoughLocatedPhotos()
    {
        var photos = new List<MemoryPhoto>();
        photos.AddRange(Burst(new(2019, 1, 1), 30, TimeSpan.FromDays(1), Home));
        photos.AddRange(Burst(new(2019, 3, 1), 10, TimeSpan.FromDays(1), Kyoto));
        var home = HomeLocator.Find(photos)!.Value;
        Assert.True(home.KmTo(Home) < 1);
        Assert.Null(HomeLocator.Find(photos.Take(HomeLocator.MinLocatedPhotos - 1)));
        // 没有「家」就不出旅行
        Assert.DoesNotContain(MemoryFinder.Find(photos.Skip(25).ToList(), Today), m => m.Kind == MemoryKind.Trip);
    }

    // ---------------- 那年今天、月度 ----------------

    [Fact]
    public void OnThisDay_WindowOfThreeDays_PastYearsOnly()
    {
        var photos = new List<MemoryPhoto>();
        photos.AddRange(Burst(new(2018, 12, 3, 10, 0, 0), 8, TimeSpan.FromHours(4)));   // 12 月 3 日起：在前后 3 天里
        photos.AddRange(Burst(new(2019, 12, 10, 10, 0, 0), 20, Minute));               // 太远
        photos.AddRange(Burst(new(2026, 11, 30, 10, 0, 0), 20, Minute));               // 今年的不算

        var otd = MemoryFinder.Find(photos, Today, home: Home).Where(m => m.Kind == MemoryKind.OnThisDay).ToList();
        var m = Assert.Single(otd);
        Assert.Equal("onthisday:2018-12-01", m.Id);
        Assert.Equal("那年今天 · 2018年12月1日", m.Title);
        Assert.Equal(8, m.CandidateIds.Count);
    }

    [Fact]
    public void OnThisDay_LeapDay_UsesFeb28InOtherYears()
    {
        var photos = Burst(new(2019, 2, 28, 10, 0, 0), 10, Minute);
        var m = Assert.Single(MemoryFinder.Find(photos, new DateTime(2028, 2, 29), home: Home), x => x.Kind == MemoryKind.OnThisDay);
        Assert.Equal("那年今天 · 2019年2月28日", m.Title);
    }

    [Fact]
    public void Months_NeedThirty_AndCoverWholeMonth()
    {
        var photos = new List<MemoryPhoto>();
        photos.AddRange(Burst(new(2018, 11, 1, 12, 0, 0), 30, TimeSpan.FromDays(0.9)));   // 11 月 1 日到 27 日
        photos.AddRange(Burst(new(2018, 10, 1, 12, 0, 0), 29, TimeSpan.FromDays(1)));     // 29 张：不够
        var months = MemoryFinder.Find(photos, Today, home: Home).Where(m => m.Kind == MemoryKind.Month).ToList();
        var m = Assert.Single(months);
        Assert.Equal("month:2018-11", m.Id);
        Assert.Equal("2018年11月", m.Title);
        Assert.Equal(new DateTime(2018, 11, 1), m.Start);
        Assert.Equal(new DateTime(2018, 12, 1).AddTicks(-1), m.End);
    }

    // ---------------- 结果稳定 ----------------

    [Fact]
    public void SameInput_SameResult_RegardlessOfInputOrder()
    {
        var photos = new List<MemoryPhoto>();
        photos.AddRange(Burst(new(2018, 11, 3, 10, 0, 0), 40, Minute, Kyoto, "京都"));
        photos.AddRange(Burst(new(2018, 11, 4, 10, 0, 0), 40, Minute, Kyoto, "大阪"));
        photos.AddRange(Burst(new(2018, 12, 1, 10, 0, 0), 30, Minute, Home, "松户市"));
        var a = MemoryFinder.Find(photos, Today, home: Home);
        var shuffled = photos.OrderBy(p => (p.Id * 7919) % 101).ToList();
        var b = MemoryFinder.Find(shuffled, Today, home: Home);
        Assert.Equal(a.Select(m => (m.Id, m.Title, string.Join(",", m.CandidateIds))), b.Select(m => (m.Id, m.Title, string.Join(",", m.CandidateIds))));
        // 两个地名一样多：按名字排，结果固定
        Assert.Equal("京都之旅 · 2018年11月3日–4日", Assert.Single(a, m => m.Kind == MemoryKind.Trip).Title);
    }

    [Theory]
    [InlineData("2019-04-05", "2019-04-05", "2019年4月5日")]
    [InlineData("2019-04-05", "2019-04-07", "2019年4月5日–7日")]
    [InlineData("2019-04-30", "2019-05-02", "2019年4月30日–5月2日")]
    [InlineData("2019-12-30", "2020-01-02", "2019年12月30日–2020年1月2日")]
    public void DateRanges(string start, string end, string expected) =>
        Assert.Equal(expected, MemoryTitles.DateRange(DateTime.Parse(start), DateTime.Parse(end)));
}
