using SmartPhoto.Core;
using SmartPhoto.Core.Geo;
using SmartPhoto.Core.Scanning;
using SmartPhoto.Core.Storage;
using SmartPhoto.Tests.Support;

namespace SmartPhoto.Tests;

/// <summary>按时间补位置（docs/design/date-location.md 3.5）。</summary>
public sealed class LocationSuggestTests : IDisposable
{
    private static readonly DateTime T0 = new(2023, 5, 3, 10, 0, 0);
    private static long At(int minutes) => T0.AddMinutes(minutes).Ticks;
    private static readonly TimeSpan Window = LocationSuggester.DefaultWindow;

    // ---------------- 计算 ----------------

    [Fact]
    public void UsesNearestReferenceInTime_EitherSide()
    {
        LocationReference[] refs = [new(100, At(0), 35.0, 139.0), new(101, At(40), 34.0, 135.0)];
        var r = LocationSuggester.Suggest([new(1, At(12)), new(2, At(30)), new(3, At(-25))], refs, Window).ToDictionary(s => s.PhotoId);

        Assert.Equal(100, r[1].ReferenceId);   // 前面 12 分钟比后面 28 分钟近
        Assert.Equal(12, r[1].MinutesApart);
        Assert.Equal(101, r[2].ReferenceId);   // 后面 10 分钟更近
        Assert.Equal(34.0, r[2].Latitude);
        Assert.Equal(100, r[3].ReferenceId);   // 只有后面有
        Assert.Equal(25, r[3].MinutesApart);
    }

    [Fact]
    public void OutsideWindow_NoSuggestion_AndTieUsesEarlier()
    {
        LocationReference[] refs = [new(100, At(0), 35.0, 139.0), new(101, At(20), 34.0, 135.0)];
        var r = LocationSuggester.Suggest([new(1, At(51)), new(2, At(-31)), new(3, At(10)), new(4, At(50))], refs, Window);
        Assert.Equal([3L, 4L], r.Select(s => s.PhotoId).Order());
        Assert.Equal(100, r.Single(s => s.PhotoId == 3).ReferenceId);   // 前后都差 10 分钟：用前面的
        Assert.Equal(30, r.Single(s => s.PhotoId == 4).MinutesApart);   // 正好 30 分钟还算
        Assert.Empty(LocationSuggester.Suggest([new(1, At(0))], [], Window));
    }

    [Fact]
    public void Group_ByDayAndPlace_NewestDayFirst()
    {
        var s = new List<LocationSuggestion>
        {
            new(1, At(0), 100, 35.0, 139.0, 3),
            new(2, At(5), 100, 35.0, 139.0, 8),
            new(3, At(60), 101, 34.0, 135.0, 1),
            new(4, T0.AddDays(1).Ticks, 102, 35.0, 139.0, 2),
            new(5, At(10), 103, 10.0, 10.0, 4),   // 附近没有地名：按坐标（0.1°）
            new(6, At(11), 104, 10.02, 10.01, 4),
        };
        var groups = LocationSuggester.Group(s, (lat, _) => lat switch { 35.0 => "松户市", 34.0 => "京都市", _ => null });

        Assert.Equal(new DateOnly(2023, 5, 4), groups[0].Day);
        Assert.Equal("松户市", groups[0].Place);
        var may3 = groups.Skip(1).ToList();
        Assert.All(may3, g => Assert.Equal(new DateOnly(2023, 5, 3), g.Day));
        var matsudo = may3.Single(g => g.Place == "松户市");
        Assert.Equal([1L, 2L], matsudo.Items.Select(i => i.PhotoId));
        Assert.Equal((3, 8), (matsudo.MinMinutes, matsudo.MaxMinutes));
        Assert.Equal(2, may3.Single(g => g.Place == "10.0, 10.0 附近").Items.Count);
    }

    // ---------------- 数据库 ----------------

    private readonly TempDir _dir = new();
    private readonly LibraryDatabase _db;
    private readonly Dictionary<string, long> _ids = new();

    public LocationSuggestTests()
    {
        var lib = _dir.File("lib");
        foreach (var name in new[] { "ref.jpg", "near.jpg", "far.jpg", "removed.jpg", "nodate.jpg" })
            _dir.Write(@"lib\" + name, name == "nodate.jpg" ? QuickTimeBuilder.JunkJpeg : ExifBuilder.Jpeg(ExifBuilder.Tiff()));
        _db = new LibraryDatabase(_dir.File("library.db"));
        _db.AddFolder(lib);
        new LibraryScanner(_db).ScanAsync().GetAwaiter().GetResult();
        foreach (var p in Core.Timeline.TimelineIndex.Load(_db).Photos) _ids[p.RelativePath] = p.Id;
        // ref 有位置；near 在 10 分钟后；far 在 35 分钟后（离 ref 太远，离 near 25 分钟）；removed 删过位置
        _db.SetUserTakenAt([(_ids["ref.jpg"], T0), (_ids["near.jpg"], T0.AddMinutes(10)), (_ids["far.jpg"], T0.AddMinutes(35)),
            (_ids["removed.jpg"], T0.AddMinutes(1))]);
        _db.SetUserLocation([_ids["ref.jpg"]], (35.78, 139.90));
        _db.SetUserLocation([_ids["removed.jpg"]], null);
    }

    public void Dispose() => _dir.Dispose();

    private IReadOnlyList<LocationSuggestion> SuggestFromDb()
    {
        var (c, r) = _db.GetLocationSuggestionInputs();
        return LocationSuggester.Suggest(c, r, Window);
    }

    [Fact]
    public void Db_OnlyRealTimes_NoRemoved_NoChaining()
    {
        var s = SuggestFromDb();
        // removed：用户删过位置；nodate：用的是文件修改时间；far：35 分钟太远
        Assert.Equal([_ids["near.jpg"]], s.Select(x => x.PhotoId));

        // 补上 near 以后，它不能当 far 的参照（不连环推）
        _db.SetSuggestedLocations(s.Select(x => (x.PhotoId, x.Latitude, x.Longitude)));
        var near = _db.GetDateLocation([_ids["near.jpg"]]).Single();
        Assert.Equal(UserLocationState.Suggested, near.UserLocation);
        Assert.Equal(35.78, near.Latitude);
        Assert.Empty(SuggestFromDb());
    }

    [Fact]
    public async Task Db_SuggestedLocationSurvivesRescan_AndCanBeReverted()
    {
        _db.SetSuggestedLocations([(_ids["near.jpg"], 35.78, 139.90)]);
        File.SetLastWriteTimeUtc(_dir.File(@"lib\near.jpg"), DateTime.UtcNow.AddMinutes(-1));
        await new LibraryScanner(_db).ScanAsync();
        Assert.Equal(139.90, _db.GetDateLocation([_ids["near.jpg"]]).Single().Longitude);

        _db.ClearUserDateLocation([_ids["near.jpg"]], date: false, location: true);
        await new LibraryScanner(_db).ScanAsync();
        var s = _db.GetDateLocation([_ids["near.jpg"]]).Single();
        Assert.Null(s.Latitude);
        Assert.Equal(UserLocationState.None, s.UserLocation);
    }

    [Fact]
    public void Db_SkippedPhotosAreNotSuggestedAgain()
    {
        _db.SetLocationSuggestionsSkipped([_ids["near.jpg"]], skip: true);
        Assert.Empty(SuggestFromDb());
        _db.SetLocationSuggestionsSkipped([_ids["near.jpg"]], skip: false);
        Assert.Single(SuggestFromDb());
    }
}
