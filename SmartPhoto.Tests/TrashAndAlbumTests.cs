using Microsoft.Data.Sqlite;
using SmartPhoto.Core.Scanning;
using SmartPhoto.Core.Storage;
using SmartPhoto.Core.Timeline;
using SmartPhoto.Tests.Support;
using static SmartPhoto.Tests.Support.QuickTimeBuilder;

namespace SmartPhoto.Tests;

/// <summary>最近删除 + 用户相簿。小照片库：一张实况（IMG_0001.JPG + .MOV）和两张普通照片。</summary>
public sealed class TrashAndAlbumTests : IDisposable
{
    private readonly TempDir _dir = new();
    private readonly string _lib;
    private readonly LibraryDatabase _db;
    private readonly LibraryScanner _scanner;

    public TrashAndAlbumTests()
    {
        _lib = _dir.File("lib");
        _dir.Write(@"lib\IMG_0001.JPG", JunkJpeg);
        _dir.Write(@"lib\IMG_0001.MOV", Mov(CidA));
        _dir.Write(@"lib\IMG_0002.JPG", JunkJpeg);
        _dir.Write(@"lib\IMG_0003.JPG", JunkJpeg);
        _db = new LibraryDatabase(_dir.File("library.db"));
        _db.AddFolder(_lib);
        _scanner = new LibraryScanner(_db);
    }

    public void Dispose() => _dir.Dispose();

    private long IdOf(string rel)
    {
        using var c = new SqliteConnection($"Data Source={_db.DatabasePath};Pooling=False");
        c.Open();
        using var cmd = c.CreateCommand();
        cmd.CommandText = "SELECT id FROM photos WHERE rel_path = $r";
        cmd.Parameters.AddWithValue("$r", rel);
        return (long)cmd.ExecuteScalar()!;
    }

    private static string Names(TimelineIndex t) =>
        string.Join(",", t.Photos.Select(p => p.RelativePath).OrderBy(x => x, StringComparer.Ordinal));

    [Fact]
    public async Task Trash_HidesFromTimeline_SurvivesRescan_AndRestores()
    {
        await _scanner.ScanAsync();
        long id2 = IdOf("IMG_0002.JPG");
        _db.SetFavorite(id2, true);
        var when = new DateTime(2026, 11, 1, 0, 0, 0, DateTimeKind.Utc);

        _db.TrashPhotos([id2], when);
        Assert.Equal("IMG_0001.JPG,IMG_0003.JPG", Names(TimelineIndex.Load(_db)));
        var trash = TimelineIndex.Load(_db, trash: true);
        Assert.Equal("IMG_0002.JPG", Names(trash));
        Assert.True(trash.Photos[0].IsTrashed);
        Assert.Equal(when.Ticks, trash.Photos[0].TrashedAtTicks);
        Assert.Equal(1, _db.CountTrash());
        Assert.Equal(2, _db.CountPhotos());

        // 文件还在原处：重新扫描不能把它从最近删除里拉回来
        await _scanner.ScanAsync();
        Assert.Equal(1, _db.CountTrash());

        // 再删一次不改时间
        _db.TrashPhotos([id2], when.AddDays(5));
        Assert.Equal(when.Ticks, TimelineIndex.Load(_db, trash: true).Photos[0].TrashedAtTicks);

        _db.RestorePhotos([id2]);
        var tl = TimelineIndex.Load(_db);
        Assert.Equal(3, tl.Count);
        Assert.True(tl.Photos[tl.IndexOf(id2)].IsFavorite);   // 收藏还在
        Assert.False(tl.Photos[tl.IndexOf(id2)].IsTrashed);
        Assert.Equal(0, _db.CountTrash());
    }

    [Fact]
    public async Task Purge_ListsExpiredOnly_WithLiveVideo()
    {
        await _scanner.ScanAsync();
        long id1 = IdOf("IMG_0001.JPG"), id2 = IdOf("IMG_0002.JPG");
        var now = new DateTime(2026, 12, 31, 0, 0, 0, DateTimeKind.Utc);
        _db.TrashPhotos([id1], now.AddDays(-31));
        _db.TrashPhotos([id2], now.AddDays(-1));

        var expired = _db.GetTrashToPurge(now.AddDays(-LibraryDatabase.TrashRetentionDays));
        var e = Assert.Single(expired);
        Assert.Equal(id1, e.Id);
        Assert.Equal(Path.Combine(_lib, "IMG_0001.JPG"), e.Path);
        Assert.Equal(Path.Combine(_lib, "IMG_0001.MOV"), e.LiveVideoPath);

        // 「立即删除」：指定的都算，不管时间；不在回收站里的不算
        var now2 = _db.GetTrashToPurge(now, [id2, IdOf("IMG_0003.JPG")]);
        Assert.Equal([id2], now2.Select(x => x.Id));

        _db.DeletePhotoRecords([id1]);
        Assert.Equal("IMG_0002.JPG", Names(TimelineIndex.Load(_db, trash: true)));
    }

    private void SetContentId(string rel, string cid)
    {
        using var c = new SqliteConnection($"Data Source={_db.DatabasePath};Pooling=False");
        c.Open();
        using var cmd = c.CreateCommand();
        cmd.CommandText = "UPDATE photos SET content_id = $c WHERE rel_path = $r";
        cmd.Parameters.AddWithValue("$c", cid);
        cmd.Parameters.AddWithValue("$r", rel);
        Assert.Equal(1, cmd.ExecuteNonQuery());
    }

    private (int Done, int Kept) Purge(params long[] ids) => TrashPurger.Purge(_db, _db.GetTrashToPurge(DateTime.MaxValue, ids),
        p => { try { File.Delete(p); return true; } catch (IOException) { return false; } });

    private bool Has(string rel) => File.Exists(Path.Combine(_lib, rel));

    /// <summary>同一张实况有两份、只有一个 MOV（2027-01-02 在真实图库里丢过 97 个视频）：删一份，留下那份的视频不能跟着走。</summary>
    [Theory]
    [InlineData(true)]    // 删的是另一个文件夹里的那份（MOV 在留下的那张旁边）
    [InlineData(false)]   // 删的是 MOV 旁边的那份
    public async Task Purge_DuplicateLivePhoto_KeepsVideoOfRemainingCopy(bool deleteCopy)
    {
        _dir.Write(@"lib\copy\IMG_0001 (1).JPG", JunkJpeg);
        await _scanner.ScanAsync();
        string first = "IMG_0001.JPG", second = @"copy\IMG_0001 (1).JPG";
        SetContentId(first, CidA); SetContentId(second, CidA);
        var (gone, stays) = deleteCopy ? (second, first) : (first, second);
        long g = IdOf(gone), s = IdOf(stays);
        _db.TrashPhotos([g], DateTime.UtcNow);

        Assert.Equal((1, 0), Purge(g));
        Assert.False(Has(gone));
        Assert.True(Has(stays));
        Assert.True(Has("IMG_0001.MOV"));
        Assert.Equal(Path.Combine(_lib, "IMG_0001.MOV"), _db.FindLiveVideo(s));

        // 留下的那份以后也删：这时视频才一起走
        _db.TrashPhotos([s], DateTime.UtcNow);
        Assert.Equal((1, 0), Purge(s));
        Assert.False(Has("IMG_0001.MOV"));
    }

    [Fact]
    public async Task Purge_BothCopies_TakesVideo_ButNotWhileOneIsOnlyTrashed()
    {
        _dir.Write(@"lib\copy\IMG_0001.JPG", JunkJpeg);
        await _scanner.ScanAsync();
        SetContentId("IMG_0001.JPG", CidA); SetContentId(@"copy\IMG_0001.JPG", CidA);
        long a = IdOf("IMG_0001.JPG"), b = IdOf(@"copy\IMG_0001.JPG");
        _db.TrashPhotos([a, b], DateTime.UtcNow);

        Assert.Equal((1, 0), Purge(b));          // a 还在「最近删除」里，可能被恢复
        Assert.True(Has("IMG_0001.MOV"));
        _dir.Write(@"lib\copy\IMG_0001.JPG", JunkJpeg);
        await _scanner.ScanAsync();
        SetContentId(@"copy\IMG_0001.JPG", CidA);
        b = IdOf(@"copy\IMG_0001.JPG");
        _db.TrashPhotos([b], DateTime.UtcNow);
        Assert.Equal((2, 0), Purge(a, b));       // 一批里两份都删
        Assert.False(Has("IMG_0001.MOV"));
    }

    [Fact]
    public async Task Purge_PhotoThatCannotBeDeleted_KeepsItsVideoAndRecord()
    {
        await _scanner.ScanAsync();
        long id = IdOf("IMG_0001.JPG");
        _db.TrashPhotos([id], DateTime.UtcNow);
        Assert.Equal((0, 1), TrashPurger.Purge(_db, _db.GetTrashToPurge(DateTime.MaxValue, [id]), _ => false));
        Assert.Equal(1, _db.CountTrash());
        Assert.NotNull(_db.FindLiveVideo(id));
    }

    [Fact]
    public async Task Purge_RawSharedByJpegAndHeic_StaysUntilLastOneGoes()
    {
        _dir.Write(@"lib\IMG_0009.CR3", [9, 9, 9]);
        _dir.Write(@"lib\IMG_0009.JPG", JunkJpeg);
        _dir.Write(@"lib\IMG_0009.HEIC", JunkJpeg);
        await _scanner.ScanAsync();
        long jpg = IdOf("IMG_0009.JPG"), heic = IdOf("IMG_0009.HEIC");
        _db.TrashPhotos([jpg, heic], DateTime.UtcNow);
        Purge(jpg);
        Assert.True(Has("IMG_0009.CR3"));
        Purge(heic);
        Assert.False(Has("IMG_0009.CR3"));
    }

    [Fact]
    public async Task Albums_CreateAddRemoveRenameDelete()
    {
        await _scanner.ScanAsync();
        long id1 = IdOf("IMG_0001.JPG"), id2 = IdOf("IMG_0002.JPG"), id3 = IdOf("IMG_0003.JPG");

        long a = _db.CreateAlbum("旅行");
        long b = _db.CreateAlbum("家人");
        _db.AddToAlbum(a, [id1, id2]);
        _db.AddToAlbum(a, [id2]);   // 重复加忽略
        _db.AddToAlbum(b, [id3]);

        var albums = _db.GetAlbums();
        Assert.Equal(["旅行", "家人"], albums.Select(x => x.Name));
        Assert.Equal(2, albums[0].Count);
        Assert.Equal(new[] { id1, id2 }.Order(), _db.GetAlbumPhotoIds(a).Order());   // id 由扫描顺序决定，不固定

        // 最近删除里的不算张数，但关系还在（恢复后回到相簿）
        _db.TrashPhotos([id2], DateTime.UtcNow);
        Assert.Equal(1, _db.GetAlbums()[0].Count);
        Assert.Contains(id2, _db.GetAlbumPhotoIds(a));

        _db.RemoveFromAlbum(a, [id1]);
        _db.RenameAlbum(a, "旅行 2026");
        Assert.Equal("旅行 2026", _db.GetAlbums()[0].Name);
        Assert.Equal([id2], _db.GetAlbumPhotoIds(a));

        // 照片记录被彻底删掉时自动移出相簿
        _db.DeletePhotoRecords([id2]);
        Assert.Empty(_db.GetAlbumPhotoIds(a));

        // 删相簿不动照片
        _db.DeleteAlbum(b);
        Assert.Equal(["旅行 2026"], _db.GetAlbums().Select(x => x.Name));
        Assert.Equal(2, TimelineIndex.Load(_db).Count);
    }
}
