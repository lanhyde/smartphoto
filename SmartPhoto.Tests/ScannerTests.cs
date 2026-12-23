using Microsoft.Data.Sqlite;
using SmartPhoto.Core;
using SmartPhoto.Core.Metadata;
using SmartPhoto.Core.Scanning;
using SmartPhoto.Core.Storage;
using SmartPhoto.Core.Timeline;
using SmartPhoto.Tests.Support;
using static SmartPhoto.Tests.Support.QuickTimeBuilder;

namespace SmartPhoto.Tests;

/// <summary>
/// 扫描 + 实况照片配对 + 时间线。用一个合成的小照片库：
///   IMG_0001.JPG + IMG_0001.MOV      实况（视频有 ID，照片读不出 ID → 同名 + 够短）
///   IMG_0002.JPG                     普通照片
///   sub\IMG_0003.HEIC + .mov         实况（视频没有 ID，扩展名大小写不同）
///   sub\Other.mov                    普通视频（15 秒）
///   sub\IMG_0004.JPG + .MOV          同名但视频 40 秒：不是实况，两个都显示
///   android\VID_1.mp4、clip.m4v      普通视频
///   android\broken.mp4               坏视频：照样进时间线
/// </summary>
public sealed class ScannerTests : IDisposable
{
    private readonly TempDir _dir = new();
    private readonly string _lib;
    private readonly LibraryDatabase _db;
    private readonly LibraryFolder _folder;
    private readonly LibraryScanner _scanner;

    public ScannerTests()
    {
        _lib = _dir.File("lib");
        Lib("IMG_0001.JPG", JunkJpeg);
        Lib("IMG_0001.MOV", Mov(CidA));
        Lib("IMG_0002.JPG", JunkJpeg);
        Lib(@"sub\IMG_0003.HEIC", JunkJpeg);
        Lib(@"sub\IMG_0003.mov", Mov(null));
        Lib(@"sub\Other.mov", Mov(null, durMs: 15_000));
        Lib(@"sub\IMG_0004.JPG", JunkJpeg);
        Lib(@"sub\IMG_0004.MOV", Mov(null, durMs: 40_000));
        Lib(@"android\VID_1.mp4", AndroidMp4(12_345));
        Lib(@"android\clip.m4v", Mov(null, moovFirst: true, creation: null));
        Lib(@"android\broken.mp4", [1, 2, 3]);

        _db = new LibraryDatabase(_dir.File("library.db"));
        _folder = _db.AddFolder(_lib);
        _scanner = new LibraryScanner(_db);
    }

    public void Dispose() => _dir.Dispose();

    private void Lib(string rel, byte[] data) => _dir.Write(Path.Combine("lib", rel), data);

    private long IdOf(string rel)
    {
        using var c = new SqliteConnection($"Data Source={_db.DatabasePath};Pooling=False");
        c.Open();
        using var cmd = c.CreateCommand();
        cmd.CommandText = "SELECT id FROM photos WHERE rel_path = $r";
        cmd.Parameters.AddWithValue("$r", rel);
        return (long)cmd.ExecuteScalar()!;
    }

    private string? Live(string rel) => _db.FindLiveVideo(IdOf(rel)) is { } p ? Path.GetRelativePath(_lib, p) : null;

    private static string Names(TimelineIndex t) =>
        string.Join(",", t.Photos.Select(p => Path.GetFileName(p.RelativePath)).OrderBy(x => x, StringComparer.Ordinal));

    [Fact]
    public async Task Scan_PutsVideosOnTimeline_AndHidesLiveCompanions()
    {
        var result = await _scanner.ScanAsync();
        Assert.Equal(ScanPhase.Completed, result.Phase);
        Assert.Equal(11, result.Found);

        var tl = TimelineIndex.Load(_db);
        Assert.Equal("IMG_0001.JPG,IMG_0002.JPG,IMG_0003.HEIC,IMG_0004.JPG,IMG_0004.MOV,Other.mov,VID_1.mp4,broken.mp4,clip.m4v", Names(tl));
        Assert.Equal(5, tl.VideoCount);
        Assert.Equal(2, _db.CountLiveVideos());
    }

    [Fact]
    public async Task Scan_ReadsVideoMetadata()
    {
        await _scanner.ScanAsync();
        var tl = TimelineIndex.Load(_db);

        var vid = tl.Photos.Single(p => p.RelativePath.EndsWith("VID_1.mp4"));
        Assert.True(vid.IsVideo);
        Assert.Equal(12_345, vid.DurationMs);
        Assert.Equal((1280, 720), (vid.Width, vid.Height));

        var other = tl.Photos.Single(p => p.RelativePath.EndsWith("Other.mov"));
        Assert.Equal(new DateTime(2019, 6, 2, 22, 12, 33), other.TakenAt);
        Assert.Equal((1080, 1920), (other.Width, other.Height));
    }

    [Fact]
    public async Task Timeline_MarksLivePhotos()
    {
        await _scanner.ScanAsync();
        var tl = TimelineIndex.Load(_db);
        var live = tl.Photos.Where(p => p.IsLive).Select(p => Path.GetFileName(p.RelativePath)).OrderBy(x => x).ToArray();
        Assert.Equal(["IMG_0001.JPG", "IMG_0003.HEIC"], live);
        // 网格上的标记和查看器用同一套规则
        foreach (var p in tl.Photos.Where(p => !p.IsVideo))
            Assert.Equal(_db.FindLiveVideo(p.Id) is not null, p.IsLive);
    }

    [Fact]
    public async Task Thumbnails_SkipHiddenLiveVideos()
    {
        await _scanner.ScanAsync();
        Assert.Equal(9, _db.CountThumbnailStates().Pending);
        var pending = _db.GetPendingThumbnails(null, 100);
        Assert.Equal(9, pending.Count);
        Assert.DoesNotContain(pending, k => k.Key.FullPath.EndsWith("IMG_0001.MOV"));
    }

    [Fact]
    public async Task LivePairing_ByNameAndDuration()
    {
        await _scanner.ScanAsync();
        Assert.Equal("IMG_0001.MOV", Live("IMG_0001.JPG"));
        Assert.Null(Live("IMG_0002.JPG"));
        Assert.Equal(@"sub\IMG_0003.mov", Live(@"sub\IMG_0003.HEIC"));
        Assert.Null(Live(@"sub\IMG_0004.JPG"));      // 同名但 40 秒，不是实况
        Assert.Null(Live(@"sub\Other.mov"));          // 视频本身不当实况照片
        Assert.Null(Live("IMG_0001.MOV"));
    }

    [Fact]
    public async Task LivePairing_ByContentIdentifier()
    {
        await _scanner.ScanAsync();
        void Photo(string rel, string? cid) => _db.UpsertPhotos([new PhotoFileRecord(_folder.Id, rel, 1, DateTime.UtcNow, "heic",
            PhotoMetadataReader.Fallback(DateTime.UtcNow) with { ContentId = cid }, PhotoMetadataReader.Revision)]);

        Photo(@"exported\renamed.heic", CidA);
        Assert.Equal("IMG_0001.MOV", Live(@"exported\renamed.heic"));   // 改名 + 换文件夹

        Photo("IMG_0001.JPG", CidB);
        Assert.Null(Live("IMG_0001.JPG"));                               // 同名但 ID 不同：碰巧同名

        Photo("IMG_0001.JPG", CidA);
        Assert.Equal("IMG_0001.MOV", Live("IMG_0001.JPG"));
    }

    [Fact]
    public async Task Rescan_IsIncremental()
    {
        await _scanner.ScanAsync();
        var second = await _scanner.ScanAsync();
        Assert.Equal(0, second.Queued);
        Assert.Equal(11, second.Unchanged);
    }

    [Fact]
    public async Task OutdatedMetadataRevision_IsReread_KeepingThumbnail()
    {
        await _scanner.ScanAsync();
        using (var c = new SqliteConnection($"Data Source={_db.DatabasePath};Pooling=False"))
        {
            c.Open();
            using var cmd = c.CreateCommand();
            cmd.CommandText = "UPDATE photos SET thumb_state = 1, meta_rev = 0 WHERE rel_path = 'IMG_0002.JPG';";
            cmd.ExecuteNonQuery();
        }
        var r = await _scanner.ScanAsync();
        Assert.Equal(1, r.Queued);
        Assert.Equal(1, Scalar("SELECT thumb_state FROM photos WHERE rel_path = 'IMG_0002.JPG'"));   // 文件没变：缩略图保留

        File.WriteAllBytes(Path.Combine(_lib, "IMG_0002.JPG"), [.. JunkJpeg, 0]);
        await _scanner.ScanAsync();
        Assert.Equal(0, Scalar("SELECT thumb_state FROM photos WHERE rel_path = 'IMG_0002.JPG'"));   // 文件变了：重新生成
    }

    [Fact]
    public async Task RemovingLiveStill_ShowsItsVideo_AndRestoringHidesItAgain()
    {
        await _scanner.ScanAsync();
        File.Delete(Path.Combine(_lib, @"sub\IMG_0003.HEIC"));
        await _scanner.ScanAsync();
        Assert.Contains(TimelineIndex.Load(_db).Photos, p => p.RelativePath.EndsWith("IMG_0003.mov"));

        Lib(@"sub\IMG_0003.HEIC", JunkJpeg);
        await _scanner.ScanAsync();
        Assert.DoesNotContain(TimelineIndex.Load(_db).Photos, p => p.RelativePath.EndsWith("IMG_0003.mov"));
    }

    [Fact]
    public async Task DeletedFiles_AreRemovedFromTimeline()
    {
        await _scanner.ScanAsync();
        File.Delete(Path.Combine(_lib, @"sub\Other.mov"));
        var r = await _scanner.ScanAsync();
        Assert.Equal(1, r.Removed);
        Assert.Equal(4, TimelineIndex.Load(_db).VideoCount);
    }

    [Fact]
    public async Task MissingFolder_IsSkipped_NotDeleted()
    {
        await _scanner.ScanAsync();
        Directory.Move(_lib, _lib + "-unplugged");   // 移动硬盘没插
        var r = await _scanner.ScanAsync();
        Assert.Equal(ScanPhase.Completed, r.Phase);
        Assert.Contains("未找到文件夹", r.Message);
        Assert.Equal(9, TimelineIndex.Load(_db).Count);
    }

    [Fact]
    public async Task TimelineModel_CountsVideosPerGroup()
    {
        await _scanner.ScanAsync();
        var tl = TimelineIndex.Load(_db);
        var model = TimelineModel.Build(tl, TimelineGrouping.Year, 4);
        var headers = model.Rows.Where(r => r.Kind == TimelineRowKind.Header).ToList();
        Assert.Equal(tl.VideoCount, headers.Sum(r => r.VideoCount));
        Assert.Equal(tl.Count, headers.Sum(r => r.Count));
    }

    [Fact]
    public async Task TimelineModel_All_IsOneContinuousGridWithoutHeaders()
    {
        await _scanner.ScanAsync();
        var tl = TimelineIndex.Load(_db);
        var model = TimelineModel.Build(tl, TimelineGrouping.All, 4);
        Assert.All(model.Rows, r => Assert.Equal(TimelineRowKind.Photos, r.Kind));
        Assert.Equal((tl.Count + 3) / 4, model.Rows.Count);
        Assert.Equal(tl.Count, model.Rows.Sum(r => r.Count));

        model.UpdateMetrics(100, 3, 48);
        Assert.Equal(model.Rows.Count * 103, model.TotalHeight);
        Assert.Equal(model.Rows.Count - 1, model.FindRowForPhoto(tl.Count - 1));
    }

    private long Scalar(string sql)
    {
        using var c = new SqliteConnection($"Data Source={_db.DatabasePath};Pooling=False");
        c.Open();
        using var cmd = c.CreateCommand();
        cmd.CommandText = sql;
        return Convert.ToInt64(cmd.ExecuteScalar());
    }
}
