using Microsoft.Data.Sqlite;
using SmartPhoto.Core;
using SmartPhoto.Core.Editing;
using SmartPhoto.Core.Scanning;
using SmartPhoto.Core.Sidecar;
using SmartPhoto.Core.Storage;
using SmartPhoto.Tests.Support;
using static SmartPhoto.Tests.Support.QuickTimeBuilder;

namespace SmartPhoto.Tests;

/// <summary>sidecar 在数据库这边（docs/design/sidecar.md 3.1、第 5 节）：触发器标「待写」、查待写、记结果、读进来。</summary>
public sealed class SidecarDatabaseTests : IDisposable
{
    private readonly TempDir _dir = new();
    private readonly LibraryDatabase _db;
    private long _a, _b;

    public SidecarDatabaseTests()
    {
        _dir.Write(@"lib\A.JPG", JunkJpeg);
        _dir.Write(@"lib\B.JPG", JunkJpeg);
        _db = new LibraryDatabase(_dir.File("library.db"));
        _db.AddFolder(_dir.File("lib"));
    }

    public void Dispose() => _dir.Dispose();

    private async Task ScanAsync()
    {
        await new LibraryScanner(_db).ScanAsync();
        _a = IdOf("A.JPG");
        _b = IdOf("B.JPG");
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

    private long[] Pending() => _db.GetPendingSidecars(100).Select(p => p.Id).ToArray();

    private void ClearPending()
    {
        foreach (var p in _db.GetPendingSidecars(100)) _db.MarkSidecarWritten(p.Id, p.UserDataAtTicks, 1);
    }

    private static readonly EditRecipe Recipe = new() { Adjust = new Adjustments { Exposure = 0.4 } };

    [Fact]
    public async Task NewlyScannedPhotos_AreNotPending()
    {
        await ScanAsync();
        Assert.Empty(Pending());
        Assert.Equal((0, 0), _db.CountSidecars());
    }

    [Fact]
    public async Task EveryKindOfChange_MarksPending()
    {
        await ScanAsync();
        _db.SetFavorite(_a, true);
        Assert.Equal([_a], Pending());
        ClearPending();

        _db.SetUserTakenAt([(_b, new DateTime(2001, 2, 3, 4, 5, 6))]);
        Assert.Equal([_b], Pending());
        ClearPending();

        _db.SetUserLocation([_a], (35.0, 139.0));
        _db.SetSuggestedLocations([(_b, 1.0, 2.0)]);
        Assert.Equal(new[] { _a, _b }.Order(), Pending().Order());   // 扫描时谁先入库不一定
        ClearPending();

        _db.SaveEdit(_a, Recipe);
        Assert.Equal([_a], Pending());
        ClearPending();

        _db.SaveEdit(_a, Recipe);   // 配方没变：不用重写
        Assert.Empty(Pending());

        _db.DeleteEdit(_a);
        Assert.Equal([_a], Pending());
        ClearPending();

        _db.SetFavorite(_b, false);   // 本来就没收藏：不算改动
        Assert.Empty(Pending());
    }

    [Fact]
    public async Task Rescan_DoesNotMarkPending()
    {
        await ScanAsync();
        _db.SetUserLocation([_a], (35.0, 139.0));
        ClearPending();
        File.SetLastWriteTimeUtc(_dir.File(@"lib\A.JPG"), DateTime.UtcNow.AddMinutes(1));   // 文件变了，扫描会重读
        await new LibraryScanner(_db).ScanAsync();
        Assert.Empty(Pending());
    }

    [Fact]
    public async Task Pending_CarriesTheUserData()
    {
        await ScanAsync();
        _db.SetFavorite(_a, true);
        _db.SetUserTakenAt([(_a, new DateTime(2001, 2, 3, 4, 5, 6))]);
        _db.SetUserLocation([_a], null);
        _db.SaveEdit(_a, Recipe);

        var p = Assert.Single(_db.GetPendingSidecars(100));
        Assert.Equal(_dir.File(@"lib\A.JPG"), p.PhotoPath);
        var d = p.Data!;
        Assert.True(d.Favorite);
        Assert.Equal(new DateTime(2001, 2, 3, 4, 5, 6), d.TakenAt);
        Assert.Equal(new SidecarLocation(UserLocationState.Removed), d.Location);
        Assert.Equal(0.4, d.Edit!.Adjust.Exposure);
        Assert.InRange(d.UpdatedAtUtc, DateTime.UtcNow.AddMinutes(-1), DateTime.UtcNow.AddMinutes(1));
        Assert.Equal(p.UserDataAtTicks, d.UpdatedAtUtc.Ticks);
    }

    [Fact]
    public async Task MarkWritten_KeepsPendingWhenChangedMeanwhile()
    {
        await ScanAsync();
        _db.SetFavorite(_a, true);
        var p = Assert.Single(_db.GetPendingSidecars(100));
        Thread.Sleep(5);
        _db.SetUserTakenAt([(_a, new DateTime(2001, 2, 3))]);   // 写文件的时候又改了
        _db.MarkSidecarWritten(p.Id, p.UserDataAtTicks, 123);
        Assert.Equal([_a], Pending());

        var q = Assert.Single(_db.GetPendingSidecars(100));
        _db.MarkSidecarWritten(q.Id, q.UserDataAtTicks, 456);
        Assert.Empty(Pending());
        Assert.Equal((0, 1), _db.CountSidecars());
        Assert.Equal(456L, Scalar($"SELECT sidecar_mtime FROM photos WHERE id = {_a}"));
    }

    [Fact]
    public async Task ApplySidecar_ReplacesEverything_WithoutMarkingPending()
    {
        await ScanAsync();
        var updated = new DateTime(2026, 1, 2, 3, 4, 5, DateTimeKind.Utc);
        var data = new SidecarData(updated, true, new DateTime(1999, 9, 9, 9, 9, 9),
            new SidecarLocation(UserLocationState.Suggested, 10.5, 20.5), Recipe);

        Assert.False(_db.ApplySidecar(_a, data, mtimeTicks: 777));
        Assert.Empty(Pending());
        var back = _db.GetUserData(_a)!;
        Assert.True(data.SameContent(back));
        Assert.Equal(updated, back.UpdatedAtUtc);
        Assert.Equal(777L, Scalar($"SELECT sidecar_mtime FROM photos WHERE id = {_a}"));
        Assert.Equal(new DateTime(1999, 9, 9, 9, 9, 9).Ticks, Scalar($"SELECT taken_at FROM photos WHERE id = {_a}"));   // 生效的值也换了
        Assert.Equal(10.5, Scalar($"SELECT lat FROM photos WHERE id = {_a}"));
        Assert.Equal(0L, Scalar($"SELECT thumb_state FROM photos WHERE id = {_a}"));   // 配方变了：缩略图重做

        // sidecar 里去掉了日期和位置：清掉，要按文件重读
        Assert.True(_db.ApplySidecar(_a, new SidecarData(updated.AddDays(1), Favorite: true), 778));
        var cleared = _db.GetUserData(_a)!;
        Assert.Null(cleared.TakenAt);
        Assert.Null(cleared.Location);
        Assert.Null(cleared.Edit);
        Assert.Equal(0L, Scalar($"SELECT meta_rev FROM photos WHERE id = {_a}"));
        Assert.Empty(Pending());
    }

    [Fact]
    public async Task LoadSidecarStates_ByRelativePath()
    {
        await ScanAsync();
        _db.SetFavorite(_a, true);
        var states = _db.LoadSidecarStates(_db.GetFolders()[0].Id);
        Assert.True(states["a.jpg"].HasUserData);
        Assert.True(states["A.JPG"].Dirty);
        Assert.False(states["B.JPG"].HasUserData);
        Assert.Null(states["B.JPG"].SidecarMTimeTicks);
    }
}
