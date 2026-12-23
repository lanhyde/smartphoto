using Microsoft.Data.Sqlite;
using SmartPhoto.Core;
using SmartPhoto.Core.Geo;
using SmartPhoto.Core.Scanning;
using SmartPhoto.Core.Sidecar;
using SmartPhoto.Core.Storage;
using SmartPhoto.Core.Timeline;
using SmartPhoto.Tests.Support;
using static SmartPhoto.Tests.Support.QuickTimeBuilder;

namespace SmartPhoto.Tests;

/// <summary>手动改地名（docs/design/place-override.md）。</summary>
public sealed class PlaceOverrideTests : IDisposable
{
    private readonly TempDir _dir = new();
    private readonly LibraryDatabase _db;
    private long _a, _b, _c;

    public PlaceOverrideTests()
    {
        _dir.Write(@"lib\A.JPG", JunkJpeg);
        _dir.Write(@"lib\B.JPG", JunkJpeg);
        _dir.Write(@"lib\C.JPG", JunkJpeg);
        _db = new LibraryDatabase(_dir.File("library.db"));
        _db.AddFolder(_dir.File("lib"));
    }

    public void Dispose() => _dir.Dispose();

    private async Task ScanAsync()
    {
        await new LibraryScanner(_db).ScanAsync();
        _a = IdOf("A.JPG");
        _b = IdOf("B.JPG");
        _c = IdOf("C.JPG");
    }

    private long IdOf(string rel) => (long)Scalar($"SELECT id FROM photos WHERE rel_path = '{rel}'")!;

    private object? Scalar(string sql)
    {
        using var c = new SqliteConnection($"Data Source={_db.DatabasePath};Pooling=False");
        c.Open();
        using var cmd = c.CreateCommand();
        cmd.CommandText = sql;
        return cmd.ExecuteScalar();
    }

    private string? UserPlace(long id) => Scalar($"SELECT user_place FROM photos WHERE id = {id}") as string;

    private long[] Pending() => [.. _db.GetPendingSidecars(100).Select(p => p.Id).Order()];

    private void ClearPending()
    {
        foreach (var p in _db.GetPendingSidecars(100)) _db.MarkSidecarWritten(p.Id, p.UserDataAtTicks, 1);
    }

    // ---------------- 地名表 ----------------

    private sealed class FakeAuto(string[] names, string[][] aliases) : IReadOnlyList<string>, IPlaceAliases
    {
        public string this[int index] => names[index];
        public int Count => names.Length;
        public IReadOnlyList<string> FoldedAliases(int place) => [.. aliases[place].Select(PlaceSearch.Fold)];
        public IEnumerator<string> GetEnumerator() => ((IEnumerable<string>)names).GetEnumerator();
        System.Collections.IEnumerator System.Collections.IEnumerable.GetEnumerator() => GetEnumerator();
    }

    private static readonly FakeAuto Auto = new(
        ["台東区", "松戸市", "鎌ケ谷市"],
        [["台東区", "Taito", "东京都", "Tokyo"], ["松戸市", "Matsudo", "千叶县"], ["鎌ケ谷市", "Kamagaya", "千叶县"]]);

    [Fact]
    public void Table_AppendsEachCustomNameOnce()
    {
        var t = new PlaceNameTable(Auto);
        Assert.Equal(0, t.Add(null, 0));
        Assert.Equal(1, t.Add("  ", 1));
        int ueno = t.Add(" 上野 ", 0);
        Assert.Equal(3, ueno);
        Assert.Equal(ueno, t.Add("上野", 0));
        int home = t.Add("外婆家", -1);
        Assert.Equal(4, home);
        Assert.Equal(5, t.Count);
        Assert.Equal(["台東区", "松戸市", "鎌ケ谷市", "上野", "外婆家"], t);
        Assert.True(t.IsCustom(ueno));
        Assert.False(t.IsCustom(2));
        Assert.Equal(3, t.AutoCount);
    }

    [Fact]
    public void Table_CustomAliasesIncludeTheAutoPlacesOfEveryPhotoUsingTheName()
    {
        var t = new PlaceNameTable(Auto);
        int work = t.Add("公司", 0);
        t.Add("公司", 1);
        var a = t.FoldedAliases(work);
        foreach (var w in new[] { "公司", "Taito", "Tokyo", "Matsudo", "千叶县" }) Assert.Contains(PlaceSearch.Fold(w), a);
        Assert.DoesNotContain(PlaceSearch.Fold("Kamagaya"), a);
        Assert.Equal(a.Count, a.Distinct().Count());
        Assert.Equal(Auto.FoldedAliases(2), t.FoldedAliases(2));
        Assert.Empty(t.FoldedAliases(99));
    }

    [Fact]
    public void Table_WorksWithoutAutoNames()
    {
        var t = new PlaceNameTable(null);
        Assert.Equal(-1, t.Add(null, -1));
        Assert.Equal(0, t.Add("外婆家", -1));
        Assert.Equal([PlaceSearch.Fold("外婆家")], t.FoldedAliases(0));
    }

    [Fact]
    public void Normalize_TrimsJoinsLinesAndCaps()
    {
        Assert.Null(PlaceNameTable.Normalize(null));
        Assert.Null(PlaceNameTable.Normalize(" \r\n "));
        Assert.Equal("上野 公园", PlaceNameTable.Normalize(" 上野\r\n公园 "));
        Assert.Equal(PlaceNameTable.MaxLength, PlaceNameTable.Normalize(new string('x', 100))!.Length);
    }

    [Fact]
    public void Search_FindsCustomNameByItselfAndByTheOriginalPlace()
    {
        var t = new PlaceNameTable(Auto);
        int ueno = t.Add("上野", 0);
        var index = new PlaceIndex(t, [ueno, 1]);
        Assert.Equal($"{ueno}|True", Norm(index.Match("上野")));
        Assert.Equal($"{ueno}|True", Norm(index.Match("台東区")));
        Assert.Equal($"{ueno}|True", Norm(index.Match("Tokyo")));
        Assert.Equal($"{ueno}|False", Norm(index.Match("东京")));   // 「东京都」的一部分
        Assert.Equal($"{1}|True", Norm(index.Match("松戸市")));
        Assert.Equal($"{ueno}|False", Norm(index.Match("上")));   // 单个字：显示名里有就算（和以前一样），写法只认完全一样
        Assert.Equal("|False", Norm(index.Match("东")));
    }

    private static string Norm((IReadOnlySet<int> Places, bool Exact) m) => $"{string.Join(",", m.Places.Order())}|{m.Exact}";

    // ---------------- 数据库 ----------------

    [Fact]
    public async Task SetUserPlace_OnlyPhotosWithLocation_AndMarksSidecarPending()
    {
        await ScanAsync();
        _db.SetUserLocation([_a, _b], (35.7, 139.8));
        ClearPending();

        var changed = _db.SetUserPlace([_a, _b, _c], "  上野 ");
        Assert.Equal(new[] { _a, _b }.Order(), changed.Order());
        Assert.Equal("上野", UserPlace(_a));
        Assert.Null(UserPlace(_c));
        Assert.Equal(new[] { _a, _b }.Order(), Pending());

        ClearPending();
        _db.SetUserPlace([_a], "上野");   // 一样的值：不算改
        Assert.Empty(Pending());

        Assert.Equal([_a], _db.SetUserPlace([_a], null));
        Assert.Null(UserPlace(_a));
        Assert.Equal([_a], Pending());
    }

    [Fact]
    public async Task GetAndSetUserPlaces_ForUndo()
    {
        await ScanAsync();
        _db.SetUserLocation([_a, _b], (35.7, 139.8));
        _db.SetUserPlace([_a], "上野");
        var before = _db.GetUserPlaces([_a, _b]);
        _db.SetUserPlace([_a, _b], "外婆家");
        _db.SetUserPlaces(before);
        Assert.Equal("上野", UserPlace(_a));
        Assert.Null(UserPlace(_b));
    }

    [Fact]
    public async Task RecentUserPlaces_DistinctNewestFirst()
    {
        await ScanAsync();
        _db.SetUserLocation([_a, _b, _c], (35.7, 139.8));
        _db.SetUserPlace([_a], "上野");
        Thread.Sleep(5);
        _db.SetUserPlace([_b], "外婆家");
        Thread.Sleep(5);
        _db.SetUserPlace([_c], "上野");
        Assert.Equal(["上野", "外婆家"], _db.GetRecentUserPlaces(8));
        Assert.Equal(["上野"], _db.GetRecentUserPlaces(1));
    }

    [Fact]
    public async Task ChangingCoordinates_ClearsTheName_AndUndoBringsItBack()
    {
        await ScanAsync();
        _db.SetUserLocation([_a, _b, _c], (35.7, 139.8));
        _db.SetUserPlace([_a, _b, _c], "上野");

        var snapshot = _db.GetDateLocation([_a]);
        Assert.Equal("上野", snapshot[0].UserPlace);
        _db.SetUserLocation([_a], (35.0, 139.0));
        Assert.Null(UserPlace(_a));
        _db.RestoreDateLocation(snapshot);
        Assert.Equal("上野", UserPlace(_a));

        _db.SetSuggestedLocations([(_b, 1.0, 2.0)]);
        Assert.Null(UserPlace(_b));

        _db.ClearUserDateLocation([_c], date: false, location: true);
        Assert.Null(UserPlace(_c));
    }

    [Fact]
    public async Task Timeline_UsesTheCustomName()
    {
        await ScanAsync();
        _db.SetUserLocation([_a, _b], (35.7, 139.8));
        _db.SetUserPlace([_a], "上野");
        var tl = TimelineIndex.Load(_db);   // 没有地名数据：自定义的照样显示
        var a = tl.Photos.Single(p => p.Id == _a);
        Assert.Equal("上野", tl.PlaceOf(a));
        Assert.Null(tl.PlaceOf(tl.Photos.Single(p => p.Id == _b)));
        Assert.Equal(["上野"], tl.TopPlaces(0, tl.Photos.Count, 3));
    }

    [Fact]
    public async Task Migration_AddsColumnAndKeepsTriggerWorking()
    {
        await ScanAsync();
        Assert.Equal(21L, Scalar("PRAGMA user_version"));
        Assert.Contains("user_place", (string)Scalar("SELECT sql FROM sqlite_master WHERE name = 'tr_photos_user_data'")!);
    }

    // ---------------- sidecar ----------------

    [Fact]
    public void SidecarFile_RoundTripsPlace()
    {
        var data = new SidecarData(new DateTime(2026, 12, 8, 1, 2, 3, DateTimeKind.Utc),
            Location: new SidecarLocation(UserLocationState.Set, 35.7, 139.8), Place: "上野");
        Assert.False((data with { Location = null }).IsEmpty);
        var json = SidecarFile.Serialize(data);
        Assert.Contains("\"place\"", json);
        var (status, back) = SidecarFile.Parse(json);
        Assert.Equal(SidecarReadStatus.Ok, status);
        Assert.Equal("上野", back!.Place);
        Assert.True(data.SameContent(back));
        Assert.False(data.SameContent(back with { Place = "外婆家" }));

        var noPlace = SidecarFile.Serialize(data with { Place = null });
        Assert.DoesNotContain("place", noPlace);
        Assert.Null(SidecarFile.Parse(noPlace).Data!.Place);
        // 不是字符串的当没有
        var odd = System.Text.RegularExpressions.Regex.Replace(json, "\"place\": \"[^\"]*\"", "\"place\": 3");
        Assert.NotEqual(json, odd);
        Assert.Equal(SidecarReadStatus.Ok, SidecarFile.Parse(odd).Status);
        Assert.Null(SidecarFile.Parse(odd).Data!.Place);
    }

    [Fact]
    public async Task Sidecar_DatabaseReadsAndAppliesPlace()
    {
        await ScanAsync();
        _db.SetUserLocation([_a], (35.7, 139.8));
        _db.SetUserPlace([_a], "上野");
        Assert.Equal("上野", _db.GetPendingSidecars(10).Single(p => p.Id == _a).Data!.Place);
        Assert.Equal("上野", _db.GetUserData(_a)!.Place);
        Assert.True(_db.LoadSidecarStates(1).Values.Single(s => s.Id == _a).HasUserData);

        ClearPending();
        var incoming = new SidecarData(DateTime.UtcNow, Location: new SidecarLocation(UserLocationState.Set, 35.7, 139.8), Place: "外婆家");
        _db.ApplySidecar(_b, incoming, 123);
        Assert.Equal("外婆家", UserPlace(_b));
        Assert.Empty(Pending());

        _db.ApplySidecar(_a, incoming with { Place = null }, 124);
        Assert.Null(UserPlace(_a));
    }

    // ---------------- 回忆 ----------------

    [Fact]
    public async Task MemoryInfo_CarriesUserPlace()
    {
        await ScanAsync();
        _db.SetUserLocation([_a], (35.7, 139.8));
        _db.SetUserPlace([_a], "上野");
        var info = _db.GetMemoryPhotoInfo();
        Assert.Equal("上野", info[_a].UserPlace);
        Assert.Null(info[_b].UserPlace);
    }

    // ---------------- 附近的地名（真实数据） ----------------

    [Fact]
    public void Nearby_RealData_OwnPlaceFirstThenNeighbours()
    {
        var geo = PlaceGeocoder.TryLoad(FindRepoFile(Path.Combine("Assets", "geo", "places.bin.gz")))!;
        var near = geo.Nearby(35.7976, 139.9646);
        var names = near.Select(n => geo.Names[n.Place]).ToList();
        Assert.StartsWith("松戸", names[0]);
        Assert.Equal(0, near[0].Km);
        Assert.Contains(names, n => n.StartsWith("鎌ケ谷"));
        Assert.Equal(names.Count, names.Distinct().Count());
        Assert.InRange(names.Count, 2, 8);
        Assert.True(near.Zip(near.Skip(1)).All(p => p.First.Km <= p.Second.Km));

        Assert.Empty(geo.Nearby(30.0, -40.0));   // 大西洋中间
        Assert.Equal(3, geo.Nearby(35.7976, 139.9646, max: 3).Count);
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
