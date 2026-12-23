using SmartPhoto.Core;
using SmartPhoto.Core.Editing;
using SmartPhoto.Core.Scanning;
using SmartPhoto.Core.Sidecar;
using SmartPhoto.Core.Storage;
using SmartPhoto.Tests.Support;
using static SmartPhoto.Tests.Support.QuickTimeBuilder;

namespace SmartPhoto.Tests;

/// <summary>扫描时读 sidecar（docs/design/sidecar.md 3.2、3.3）。</summary>
public sealed class SidecarScanTests : IDisposable
{
    private readonly TempDir _dir = new();
    private readonly LibraryDatabase _db;
    private readonly LibraryScanner _scanner;
    private readonly SidecarWriter _writer;

    private static readonly EditRecipe Recipe = new() { Adjust = new Adjustments { Contrast = 0.25 } };

    public SidecarScanTests()
    {
        _dir.Write(@"lib\A.JPG", JunkJpeg);
        _dir.Write(@"lib\B.JPG", JunkJpeg);
        _db = new LibraryDatabase(_dir.File("library.db"));
        _db.AddFolder(_dir.File("lib"));
        _scanner = new LibraryScanner(_db);
        _writer = new SidecarWriter(_db);
    }

    public void Dispose()
    {
        _writer.Dispose();
        _dir.Dispose();
    }

    private string Lib(string rel) => _dir.File(Path.Combine("lib", rel));
    private SidecarState State(string rel) => _db.LoadSidecarStates(_db.GetFolders()[0].Id)[rel];
    private SidecarData Data(string rel) => _db.GetUserData(State(rel).Id)!;

    private static void WriteSidecar(string photoPath, SidecarData data)
    {
        File.WriteAllText(SidecarFile.PathFor(photoPath), SidecarFile.Serialize(data));
        // 测试跑得快：确保修改时间和刚写过的不一样
        File.SetLastWriteTimeUtc(SidecarFile.PathFor(photoPath), DateTime.UtcNow.AddSeconds(Random.Shared.Next(10, 1000)));
    }

    [Fact]
    public async Task NewLibrary_ReadsSidecarsBack()
    {
        WriteSidecar(Lib("A.JPG"), new SidecarData(new DateTime(2026, 1, 1, 0, 0, 0, DateTimeKind.Utc), true,
            new DateTime(1999, 12, 31, 23, 59, 0), new SidecarLocation(UserLocationState.Set, 35.5, 139.5), Recipe));

        var r = await _scanner.ScanAsync();
        Assert.Equal(1, r.SidecarsRead);
        Assert.Equal(2, r.Found);   // sidecar 不算照片

        var d = Data("A.JPG");
        Assert.True(d.Favorite);
        Assert.Equal(new DateTime(1999, 12, 31, 23, 59, 0), d.TakenAt);
        Assert.Equal(35.5, d.Location!.Latitude);
        Assert.Equal(0.25, d.Edit!.Adjust.Contrast);
        Assert.Equal(0, _db.CountSidecars().Pending);
        Assert.False(Data("B.JPG").Favorite);

        Assert.Equal(0, (await _scanner.ScanAsync()).SidecarsRead);   // 读过的不再读
    }

    [Fact]
    public async Task OwnWrites_AreNotReadBack()
    {
        await _scanner.ScanAsync();
        _db.SetFavorite(State("A.JPG").Id, true);
        Assert.Equal(1, _writer.FlushOnce());
        var mtime = State("A.JPG").SidecarMTimeTicks;

        Assert.Equal(0, (await _scanner.ScanAsync()).SidecarsRead);
        Assert.Equal(mtime, State("A.JPG").SidecarMTimeTicks);
        Assert.Equal(0, _db.CountSidecars().Pending);
    }

    [Fact]
    public async Task NewerOutsideChange_IsApplied()
    {
        await _scanner.ScanAsync();
        _db.SetFavorite(State("A.JPG").Id, true);
        _writer.FlushOnce();

        // 另一台电脑（同步过来）：取消收藏、加了位置
        WriteSidecar(Lib("A.JPG"), new SidecarData(DateTime.UtcNow.AddMinutes(5),
            Location: new SidecarLocation(UserLocationState.Suggested, 1.5, 2.5)));
        Assert.Equal(1, (await _scanner.ScanAsync()).SidecarsRead);

        var d = Data("A.JPG");
        Assert.False(d.Favorite);
        Assert.Equal(UserLocationState.Suggested, d.Location!.State);
        Assert.Equal(0, _db.CountSidecars().Pending);
    }

    [Fact]
    public async Task OlderOutsideChange_IsOverwrittenByTheDatabase()
    {
        await _scanner.ScanAsync();
        _db.SetFavorite(State("A.JPG").Id, true);
        _writer.FlushOnce();

        WriteSidecar(Lib("A.JPG"), new SidecarData(new DateTime(2020, 1, 1, 0, 0, 0, DateTimeKind.Utc)));   // 旧的：没收藏
        Assert.Equal(0, (await _scanner.ScanAsync()).SidecarsRead);
        Assert.True(Data("A.JPG").Favorite);
        Assert.Equal(1, _db.CountSidecars().Pending);

        _writer.FlushOnce();
        Assert.True(SidecarFile.Read(SidecarFile.PathFor(Lib("A.JPG"))).Data!.Favorite);
    }

    [Fact]
    public async Task ClearingDateInSidecar_RereadsTheFileDate()
    {
        await _scanner.ScanAsync();
        var id = State("A.JPG").Id;
        long fileDate = _db.GetDateLocation([id])[0].TakenAtTicks;
        _db.SetUserTakenAt([(id, new DateTime(1990, 1, 1))]);
        _writer.FlushOnce();

        WriteSidecar(Lib("A.JPG"), new SidecarData(DateTime.UtcNow.AddMinutes(5), Favorite: true));
        await _scanner.ScanAsync();
        var s = _db.GetDateLocation([id])[0];
        Assert.Null(s.UserTakenAtTicks);
        Assert.Equal(fileDate, s.TakenAtTicks);
    }

    [Fact]
    public async Task MovedTogether_FollowsThePhoto_OrphansAreIgnored()
    {
        await _scanner.ScanAsync();
        _db.SetFavorite(State("A.JPG").Id, true);
        _writer.FlushOnce();

        Directory.CreateDirectory(Lib("sub"));
        File.Move(Lib("A.JPG"), Lib(@"sub\A2.JPG"));
        File.Move(SidecarFile.PathFor(Lib("A.JPG")), SidecarFile.PathFor(Lib(@"sub\A2.JPG")));
        WriteSidecar(Lib("GONE.JPG"), new SidecarData(DateTime.UtcNow, Favorite: true));   // 没有这张照片

        await _scanner.ScanAsync();
        Assert.True(Data(@"sub\A2.JPG").Favorite);
        Assert.True(File.Exists(SidecarFile.PathFor(Lib("GONE.JPG"))));
    }

    [Fact]
    public async Task BadOrNewerFiles_AreLeftAlone()
    {
        File.WriteAllText(SidecarFile.PathFor(Lib("A.JPG")), "{ broken");
        File.WriteAllText(SidecarFile.PathFor(Lib("B.JPG")), """{"app":"SmartPhoto","v":9,"updatedAt":"2030-01-01T00:00:00Z","favorite":true}""");
        var logged = new List<string>();
        _scanner.Log = (m, _) => logged.Add(m);

        Assert.Equal(0, (await _scanner.ScanAsync()).SidecarsRead);
        Assert.Equal(2, logged.Count);
        Assert.False(Data("B.JPG").Favorite);
        Assert.Equal(0, (await _scanner.ScanAsync()).SidecarsRead);
        Assert.Equal(2, logged.Count);   // 看过的不再读、不再记日志
    }

    [Fact]
    public async Task Disabled_IgnoresSidecars()
    {
        WriteSidecar(Lib("A.JPG"), new SidecarData(DateTime.UtcNow, Favorite: true));
        _scanner.ReadSidecars = false;
        Assert.Equal(0, (await _scanner.ScanAsync()).SidecarsRead);
        Assert.False(Data("A.JPG").Favorite);
    }
}
