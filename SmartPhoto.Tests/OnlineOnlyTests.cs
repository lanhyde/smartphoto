using Microsoft.Data.Sqlite;
using SmartPhoto.Core;
using SmartPhoto.Core.Scanning;
using SmartPhoto.Core.Storage;
using SmartPhoto.Core.Timeline;
using SmartPhoto.Tests.Support;

namespace SmartPhoto.Tests;

/// <summary>
/// 网盘「仅在线」的文件（docs/design/folder-watch.md 2.1）：入库但不读内容，后台任务跳过，变成本地后补读。
/// 测试里用 NTFS 的 OFFLINE 属性代替网盘的 RECALL_ON_DATA_ACCESS（后者只有网盘能设）；
/// 扫描时把文件独占打开，谁去读它就会失败（记成扫描错误）。
/// </summary>
public sealed class OnlineOnlyTests : IDisposable
{
    private readonly TempDir _dir = new();
    private readonly LibraryDatabase _db;
    private readonly LibraryScanner _scanner;
    private readonly string _photo;

    public OnlineOnlyTests()
    {
        _photo = _dir.Write(@"lib\2019-06-02 221233.jpg", ExifBuilder.Jpeg(ExifBuilder.Tiff()));
        _dir.Write(@"lib\LOCAL.JPG", ExifBuilder.Jpeg(ExifBuilder.Tiff()));
        _db = new LibraryDatabase(_dir.File("library.db"));
        _db.AddFolder(_dir.File("lib"));
        _scanner = new LibraryScanner(_db);
    }

    public void Dispose()
    {
        File.SetAttributes(_photo, FileAttributes.Normal);
        _dir.Dispose();
    }

    private object? Scalar(string sql)
    {
        using var c = new SqliteConnection($"Data Source={_db.DatabasePath};Pooling=False");
        c.Open();
        using var cmd = c.CreateCommand();
        cmd.CommandText = sql;
        return cmd.ExecuteScalar();
    }

    private const string Row = "FROM photos WHERE rel_path = '2019-06-02 221233.jpg'";

    /// <summary>扫描时独占打开照片：扫描器要是读了内容，就会失败、记一个错误。</summary>
    private async Task<ScanProgress> ScanWithoutReadingAsync()
    {
        using var locked = new FileStream(_photo, FileMode.Open, FileAccess.Read, FileShare.None);
        return await _scanner.ScanAsync();
    }

    [Fact]
    public void Attributes()
    {
        Assert.True(LibraryScanner.IsOnlineOnly((FileAttributes)0x400000));   // RECALL_ON_DATA_ACCESS（OneDrive 等）
        Assert.True(LibraryScanner.IsOnlineOnly((FileAttributes)0x40000));    // RECALL_ON_OPEN
        Assert.True(LibraryScanner.IsOnlineOnly(FileAttributes.Offline));
        Assert.False(LibraryScanner.IsOnlineOnly(FileAttributes.Archive | FileAttributes.ReadOnly));
        Assert.False(LibraryScanner.IsOnlineOnly((FileAttributes)0x80000));   // PINNED：「始终保留在此设备上」
    }

    [Fact]
    public async Task OnlineOnly_IsIndexedWithoutReading()
    {
        File.SetAttributes(_photo, FileAttributes.Offline);
        var r = await ScanWithoutReadingAsync();
        Assert.Equal(0, r.Errors);
        Assert.Equal(2, r.Found);

        Assert.Equal(1L, Scalar($"SELECT online_only {Row}"));
        Assert.Equal(0L, Scalar($"SELECT meta_rev {Row}"));
        Assert.Equal((long)TakenAtSource.FileName, Scalar($"SELECT taken_at_source {Row}"));   // 时间按文件名
        Assert.Equal(new DateTime(2019, 6, 2, 22, 12, 33).Ticks, Scalar($"SELECT taken_at {Row}"));
        Assert.Equal(1, _db.CountOnlineOnly());

        var t = TimelineIndex.Load(_db);
        Assert.True(t.Photos.Single(p => p.RelativePath.StartsWith("2019")).IsOnlineOnly);
        Assert.False(t.Photos.Single(p => p.RelativePath == "LOCAL.JPG").IsOnlineOnly);

        // 后台任务不碰它：缩略图、文字识别都不在待办里
        var id = (long)Scalar($"SELECT id {Row}")!;
        Assert.DoesNotContain(_db.GetPendingThumbnails(null, 100), x => x.Key.Id == id);
        Assert.DoesNotContain(_db.GetOcrPending("zh-Hans", 100), x => x.Id == id);
        Assert.Equal(1, _db.CountThumbnailStates().Pending);   // 只有 LOCAL.JPG

        // 还是仅在线：再扫也不读
        Assert.Equal(0, (await ScanWithoutReadingAsync()).Errors);
    }

    [Fact]
    public async Task BecomingLocal_ReadsTheMetadata()
    {
        File.SetAttributes(_photo, FileAttributes.Offline);
        await _scanner.ScanAsync();

        File.SetAttributes(_photo, FileAttributes.Normal);   // 网盘下载下来了：大小和修改时间都没变
        var r = await _scanner.ScanAsync();
        Assert.Equal(0, r.Errors);
        Assert.Equal(0L, Scalar($"SELECT online_only {Row}"));
        Assert.NotEqual(0L, Scalar($"SELECT meta_rev {Row}"));
        Assert.Equal((long)TakenAtSource.ExifOriginal, Scalar($"SELECT taken_at_source {Row}"));   // 读到 EXIF 了
        Assert.Equal(0, _db.CountOnlineOnly());
    }

    [Fact]
    public async Task FreeingUpSpace_KeepsWhatWasRead()
    {
        await _scanner.ScanAsync();
        var rev = Scalar($"SELECT meta_rev {Row}");
        Assert.Equal((long)TakenAtSource.ExifOriginal, Scalar($"SELECT taken_at_source {Row}"));

        File.SetAttributes(_photo, FileAttributes.Offline);   // 「释放空间」：变回仅在线
        var r = await ScanWithoutReadingAsync();
        Assert.Equal(0, r.Errors);
        Assert.Equal(1L, Scalar($"SELECT online_only {Row}"));
        Assert.Equal(rev, Scalar($"SELECT meta_rev {Row}"));                                         // 读过的元数据不扔
        Assert.Equal((long)TakenAtSource.ExifOriginal, Scalar($"SELECT taken_at_source {Row}"));
    }
}
