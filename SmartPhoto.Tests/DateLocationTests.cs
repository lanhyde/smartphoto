using SmartPhoto.Core;
using SmartPhoto.Core.Scanning;
using SmartPhoto.Core.Storage;
using SmartPhoto.Tests.Support;
using static SmartPhoto.Tests.Support.QuickTimeBuilder;

namespace SmartPhoto.Tests;

/// <summary>修改拍摄日期和位置（docs/design/date-location.md）：用户值、重新扫描、撤销、复原、文件名日期。</summary>
public sealed class DateLocationTests : IDisposable
{
    private readonly TempDir _dir = new();
    private readonly LibraryDatabase _db;
    private readonly LibraryScanner _scanner;
    private readonly DateTime _mtime = new(2021, 3, 25, 1, 2, 3, DateTimeKind.Utc);

    public DateLocationTests()
    {
        var lib = _dir.File("lib");
        foreach (var name in new[] { "2020-12-04 161108.jpg", "IMG_0002.JPG" })
        {
            var path = _dir.Write(@"lib\" + name, ExifBuilder.Jpeg(ExifBuilder.Tiff()));
            File.SetLastWriteTimeUtc(path, _mtime);
        }
        _db = new LibraryDatabase(_dir.File("library.db"));
        _db.AddFolder(lib);
        _scanner = new LibraryScanner(_db);
    }

    public void Dispose() => _dir.Dispose();

    private DateLocationState State(string rel)
    {
        var tl = Core.Timeline.TimelineIndex.Load(_db);
        long id = tl.Photos.Single(p => p.RelativePath == rel).Id;
        return _db.GetDateLocation([id]).Single();
    }

    private static readonly DateTime ExifDate = new(2019, 6, 2, 22, 12, 33);   // ExifBuilder.DateTaken

    [Fact]
    public async Task Scan_UsesExifFirst_ThenFileName()
    {
        // 两个文件都有 EXIF 拍摄时间：文件名不起作用
        await _scanner.ScanAsync();
        Assert.Equal(TakenAtSource.ExifOriginal, State("2020-12-04 161108.jpg").TakenAtSource);

        // 没有 EXIF 的：用文件名
        var path = _dir.Write(@"lib\Screenshot 2024-11-28 010337.jpg", JunkJpeg);
        File.SetLastWriteTimeUtc(path, _mtime);
        await _scanner.ScanAsync();
        var s = State("Screenshot 2024-11-28 010337.jpg");
        Assert.Equal(TakenAtSource.FileName, s.TakenAtSource);
        Assert.Equal(new DateTime(2024, 11, 28, 1, 3, 37).Ticks, s.TakenAtTicks);
    }

    [Fact]
    public async Task UserValues_SurviveRescan_EvenWhenFileChanges()
    {
        await _scanner.ScanAsync();
        var id = State("IMG_0002.JPG").Id;
        var when = new DateTime(1998, 8, 1, 12, 0, 0);
        _db.SetUserTakenAt([(id, when)]);
        _db.SetUserLocation([id], (35.0116, 135.7681));

        var s = _db.GetDateLocation([id]).Single();
        Assert.Equal(when.Ticks, s.TakenAtTicks);
        Assert.Equal(TakenAtSource.UserSet, s.TakenAtSource);
        Assert.Equal(35.0116, s.Latitude);
        Assert.Equal(UserLocationState.Set, s.UserLocation);

        // 文件变了（修改时间变）：重新读元数据，但用户值优先
        File.SetLastWriteTimeUtc(_dir.File(@"lib\IMG_0002.JPG"), _mtime.AddDays(1));
        await _scanner.ScanAsync();
        s = _db.GetDateLocation([id]).Single();
        Assert.Equal(when.Ticks, s.TakenAtTicks);
        Assert.Equal(TakenAtSource.UserSet, s.TakenAtSource);
        Assert.Equal(135.7681, s.Longitude);
    }

    [Fact]
    public async Task RemovedLocation_StaysRemovedAfterRescan()
    {
        await _scanner.ScanAsync();
        var id = State("IMG_0002.JPG").Id;
        _db.SetUserLocation([id], (35.0, 139.0));
        _db.SetUserLocation([id], null);
        File.SetLastWriteTimeUtc(_dir.File(@"lib\IMG_0002.JPG"), _mtime.AddDays(1));
        await _scanner.ScanAsync();
        var s = _db.GetDateLocation([id]).Single();
        Assert.Null(s.Latitude);
        Assert.Equal(UserLocationState.Removed, s.UserLocation);
    }

    [Fact]
    public async Task Restore_PutsBackExactState()
    {
        await _scanner.ScanAsync();
        var id = State("IMG_0002.JPG").Id;
        var before = _db.GetDateLocation([id]);
        _db.SetUserTakenAt([(id, new DateTime(2000, 1, 1))]);
        _db.SetUserLocation([id], (1, 2));
        _db.RestoreDateLocation(before);
        Assert.Equal(before.Single(), _db.GetDateLocation([id]).Single());
    }

    [Fact]
    public async Task Clear_ThenReread_ReturnsFileValues()
    {
        await _scanner.ScanAsync();
        var original = State("IMG_0002.JPG");
        var id = original.Id;
        _db.SetUserTakenAt([(id, new DateTime(2000, 1, 1))]);
        _db.SetUserLocation([id], (1, 2));

        // 只复原日期：位置还是用户的
        foreach (var f in _db.ClearUserDateLocation([id], date: true, location: false))
            _db.UpsertPhotos([LibraryScanner.ReadRecord(f.FolderId, f.FolderPath, f.RelativePath, f.Format)!]);
        var s = _db.GetDateLocation([id]).Single();
        Assert.Equal(original.TakenAtTicks, s.TakenAtTicks);
        Assert.Equal(original.TakenAtSource, s.TakenAtSource);
        Assert.Null(s.UserTakenAtTicks);
        Assert.Equal(1.0, s.Latitude);

        foreach (var f in _db.ClearUserDateLocation([id], date: false, location: true))
            _db.UpsertPhotos([LibraryScanner.ReadRecord(f.FolderId, f.FolderPath, f.RelativePath, f.Format)!]);
        Assert.Equal(original, _db.GetDateLocation([id]).Single());
    }

    [Fact]
    public async Task Clear_MarksForReread_WhenFileCannotBeReadNow()
    {
        await _scanner.ScanAsync();
        var id = State("IMG_0002.JPG").Id;
        _db.SetUserTakenAt([(id, new DateTime(2000, 1, 1))]);
        _db.ClearUserDateLocation([id], date: true, location: true);
        // 没有马上重读：下一次扫描会因为 meta_rev = 0 重读
        await _scanner.ScanAsync();
        Assert.Equal(ExifDate.Ticks, _db.GetDateLocation([id]).Single().TakenAtTicks);
    }
}
