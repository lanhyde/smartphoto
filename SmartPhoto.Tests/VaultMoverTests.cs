using Microsoft.Data.Sqlite;
using SmartPhoto.Core.Scanning;
using SmartPhoto.Core.Sidecar;
using SmartPhoto.Core.Storage;
using SmartPhoto.Core.Timeline;
using SmartPhoto.Core.Vault;
using SmartPhoto.Tests.Support;
using static SmartPhoto.Tests.Support.QuickTimeBuilder;

namespace SmartPhoto.Tests;

/// <summary>
/// 照片在图库和私密相册之间搬（docs/design/private-album.md 3）。照片库：
///   IMG_0001.JPG + .MOV   实况
///   IMG_0002.JPG          收藏过
///   IMG_0003.CR3 + .JPG   RAW+JPEG
///   IMG_0004.JPG          不动
/// </summary>
public sealed class VaultMoverTests : IDisposable
{
    private readonly TempDir _dir = new();
    private readonly string _lib, _cache;
    private readonly LibraryDatabase _db;
    private readonly LibraryScanner _scanner;
    private PhotoVault _vault = null!;

    public VaultMoverTests()
    {
        _lib = _dir.File("lib");
        _cache = _dir.File("thumbs");
        _dir.Write(@"lib\IMG_0001.JPG", [0xFF, 0xD8, 1, 1, 0xFF, 0xD9]);
        _dir.Write(@"lib\IMG_0001.MOV", Mov(CidA));
        _dir.Write(@"lib\IMG_0002.JPG", [0xFF, 0xD8, 2, 2, 2, 0xFF, 0xD9]);
        _dir.Write(@"lib\IMG_0003.CR3", [3, 3, 3, 3]);
        _dir.Write(@"lib\IMG_0003.JPG", [0xFF, 0xD8, 3, 0xFF, 0xD9]);
        _dir.Write(@"lib\IMG_0004.JPG", [0xFF, 0xD8, 4, 0xFF, 0xD9]);
        _db = new LibraryDatabase(_dir.File("library.db"));
        _db.AddFolder(_lib);
        _scanner = new LibraryScanner(_db);
    }

    public void Dispose()
    {
        _vault?.Dispose();
        SqliteConnection.ClearAllPools();
        _dir.Dispose();
    }

    private async Task InitAsync()
    {
        await _scanner.ScanAsync();
        (_vault, _) = await PhotoVault.CreateAsync(_dir.File("vault"), "pw", new KdfParams(1024, 1, 1));
    }

    private long IdOf(string rel) => _db.IdOfPath(Path.Combine(_lib, rel)) ?? throw new InvalidOperationException(rel);

    private string Lib(string rel) => Path.Combine(_lib, rel);

    private static string Names(TimelineIndex t) =>
        string.Join(",", t.Photos.Select(p => p.RelativePath).OrderBy(x => x, StringComparer.Ordinal));

    private VaultMover Mover() => new(_vault, _db, _cache);

    /// <summary>数据库开着也能读原始字节。</summary>
    private static byte[] ReadShared(string path)
    {
        using var fs = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
        using var ms = new MemoryStream();
        fs.CopyTo(ms);
        return ms.ToArray();
    }

    [Fact]
    public async Task MoveIn_EncryptsAndRemovesEverythingReadable()
    {
        await InitAsync();
        long live = IdOf("IMG_0001.JPG"), fav = IdOf("IMG_0002.JPG"), pair = IdOf("IMG_0003.JPG");
        _db.SetFavorite(fav, true);
        // 缩略图缓存里放一个假的
        var thumbDir = Path.Combine(_cache, (fav & 0xFF).ToString("x2"));
        Directory.CreateDirectory(thumbDir);
        var thumb = Path.Combine(thumbDir, $"{fav}_abc_320.jpg");
        File.WriteAllBytes(thumb, [7, 7, 7]);
        File.WriteAllText(SidecarFile.PathFor(Lib("IMG_0002.JPG")), "{}");
        var originalBytes = File.ReadAllBytes(Lib("IMG_0001.MOV"));

        var result = await Mover().MoveInAsync([live, fav, pair], null, CancellationToken.None);

        Assert.Equal(3, result.Done);
        Assert.Empty(result.Problems);
        // 原文件、实况视频、RAW、sidecar 都没了，只剩不动的那张
        Assert.Equal(["IMG_0004.JPG"], Directory.GetFiles(_lib).Select(Path.GetFileName));
        // 图库里也没了（藏着的实况视频、RAW 记录也删了）
        Assert.Equal("IMG_0004.JPG", Names(TimelineIndex.Load(_db)));
        Assert.Equal(1, _db.CountPhotos());
        Assert.Null(_db.IdOfPath(Lib("IMG_0001.MOV")));
        Assert.Null(_db.IdOfPath(Lib("IMG_0003.CR3")));
        Assert.False(File.Exists(thumb));

        // 保险库里：4 项（实况算一项、RAW 单独一项）
        var items = _vault.Items;
        Assert.Equal(["IMG_0001.JPG", "IMG_0002.JPG", "IMG_0003.CR3", "IMG_0003.JPG"], items.Select(i => i.OriginalName).Order());
        var liveItem = items.Single(i => i.OriginalName == "IMG_0001.JPG");
        Assert.Equal("IMG_0001.MOV", liveItem.LiveVideoName);
        Assert.Equal(originalBytes, await _vault.ReadAllAsync(liveItem, VaultFileKind.LiveVideo));
        var favItem = items.Single(i => i.OriginalName == "IMG_0002.JPG");
        Assert.True(favItem.IsFavorite);
        Assert.NotNull(favItem.SidecarJson);
        Assert.Equal([7, 7, 7], await _vault.ReadAllAsync(favItem, VaultFileKind.Thumbnail));
        Assert.Equal(Lib("IMG_0002.JPG"), favItem.OriginalPath);
    }

    /// <summary>同一张实况有两份、只有一个 MOV：移一份进来，留在图库的那份还要能动（原文件是直接删的，没有回收站）。</summary>
    [Fact]
    public async Task MoveIn_DuplicateLivePhoto_LeavesVideoForRemainingCopy()
    {
        _dir.Write(@"lib\copy\IMG_0001.JPG", [0xFF, 0xD8, 1, 1, 0xFF, 0xD9]);
        await InitAsync();
        using (var c = new SqliteConnection($"Data Source={_db.DatabasePath};Pooling=False"))
        {
            c.Open();
            using var cmd = c.CreateCommand();
            cmd.CommandText = "UPDATE photos SET content_id = $c WHERE stem LIKE '%IMG_0001'";
            cmd.Parameters.AddWithValue("$c", CidA);
            Assert.Equal(3, cmd.ExecuteNonQuery());
        }
        long a = IdOf("IMG_0001.JPG"), b = IdOf(@"copy\IMG_0001.JPG");
        var mov = File.ReadAllBytes(Lib("IMG_0001.MOV"));

        var r1 = await Mover().MoveInAsync([b], null, CancellationToken.None);
        Assert.Equal(1, r1.Done);
        Assert.Empty(r1.Problems);
        Assert.DoesNotContain(r1.Moved, m => m.Path.EndsWith(".MOV", StringComparison.OrdinalIgnoreCase));
        Assert.Equal(mov, File.ReadAllBytes(Lib("IMG_0001.MOV")));
        Assert.Equal(Lib("IMG_0001.MOV"), _db.FindLiveVideo(a));
        Assert.Equal(mov, await _vault.ReadAllAsync(Assert.Single(_vault.Items), VaultFileKind.LiveVideo));   // 保险库里那份是完整的

        var r2 = await Mover().MoveInAsync([a], null, CancellationToken.None);   // 最后一份：视频一起移走
        Assert.Equal(1, r2.Done);
        Assert.False(File.Exists(Lib("IMG_0001.MOV")));
    }

    [Fact]
    public async Task MoveIn_LockedOriginal_StaysPut()
    {
        await InitAsync();
        long id = IdOf("IMG_0004.JPG");
        VaultMoveResult result;
        using (new FileStream(Lib("IMG_0004.JPG"), FileMode.Open, FileAccess.Read, FileShare.Read))   // 别的程序开着
            result = await Mover().MoveInAsync([id], null, CancellationToken.None);
        Assert.Equal(0, result.Done);
        Assert.Contains("无法删除", Assert.Single(result.Problems).Reason);
        Assert.True(File.Exists(Lib("IMG_0004.JPG")));
        Assert.Empty(_vault.Items);
        Assert.Empty(Directory.GetFiles(Path.Combine(_vault.Root, "items")));
        Assert.Equal(id, IdOf("IMG_0004.JPG"));
    }

    [Fact]
    public async Task MoveIn_ReportsMovedFiles_AndClearsImportDestPath()
    {
        await InitAsync();
        _db.AddImportRecords([
            new("dev", "iPhone", "k1", "IMG_0003.JPG", 5, null, Lib("IMG_0003.JPG"), DateTime.UtcNow),
            new("dev", "iPhone", "k2", "IMG_0004.JPG", 5, null, Lib("IMG_0004.JPG"), DateTime.UtcNow),
        ]);
        var rawInfo = new FileInfo(Lib("IMG_0003.CR3"));
        var raw = (Length: rawInfo.Length, LastWriteTimeUtc: rawInfo.LastWriteTimeUtc);   // 移之前读
        var result = await Mover().MoveInAsync([IdOf("IMG_0003.JPG")], null, CancellationToken.None);

        // 照片和 RAW 都报上来，大小、修改时间是删之前的
        Assert.Equal(["IMG_0003.CR3", "IMG_0003.JPG"], result.Moved.Select(m => Path.GetFileName(m.Path)).Order().ToArray());
        var movedRaw = result.Moved.Single(m => m.Path.EndsWith(".CR3"));
        Assert.Equal((raw.Length, raw.LastWriteTimeUtc.Ticks), (movedRaw.Size, movedRaw.MTimeTicks));

        // 导入记录：移走的那张路径清空（去重用的文件名留着），别的不动
        var history = _db.GetImportHistory().ToDictionary(r => r.ItemKey);
        Assert.Equal("", history["k1"].DestPath);
        Assert.Equal("IMG_0003.JPG", history["k1"].FileName);
        Assert.Equal(Lib("IMG_0004.JPG"), history["k2"].DestPath);
    }

    private sealed class CancelAt(CancellationTokenSource cts, int at) : IProgress<(int Done, int Total)>
    {
        public void Report((int Done, int Total) value) { if (value.Done == at) cts.Cancel(); }
    }

    [Fact]
    public async Task MoveIn_Stopped_KeepsWhatMovedAndStillCleansUp()
    {
        await InitAsync();
        using var cts = new CancellationTokenSource();
        // 第二张开始前点「停止」
        var result = await Mover().MoveInAsync([IdOf("IMG_0002.JPG"), IdOf("IMG_0004.JPG")], new CancelAt(cts, 1), cts.Token);
        Assert.True(result.Cancelled);
        Assert.Equal(1, result.Done);
        Assert.Equal("IMG_0002.JPG", Path.GetFileName(Assert.Single(result.Moved).Path));   // 移进去的那张照样报上来清痕迹
        Assert.True(result.DatabaseScrubbed);
        Assert.False(File.Exists(Lib("IMG_0002.JPG")));
        Assert.True(File.Exists(Lib("IMG_0004.JPG")));   // 没轮到的不动
        Assert.Single(_vault.Items);
    }

    [Fact]
    public void Traces_SweepThumbnailsByStamp_TempExportsByName_LogsByPath()
    {
        var moved = new MovedFile(@"C:\Pics\IMG_1.HEIC", 1234, 638_000_000_000_000_000);
        var stamp = Core.Thumbnails.ThumbnailService.CacheStamp(moved.Size, moved.MTimeTicks);
        var other = Core.Thumbnails.ThumbnailService.CacheStamp(999, moved.MTimeTicks);

        // 缩略图：不管 id，按版本戳（编辑过的带配方哈希也算）
        var cache = _dir.File("cache");
        _dir.Write($@"cache\0a\10_{stamp:x16}_320.jpg", [1]);          // 现在的 id
        _dir.Write($@"cache\ff\7_{stamp:x16}_abcd_320.jpg", [1]);      // 以前的 id、编辑过
        _dir.Write($@"cache\0b\11_{other:x16}_320.jpg", [1]);          // 别的照片
        _dir.Write($@"cache\0c\12_{stamp:x16}_320.jpg", [1]);          // 图库里一模一样的副本（同大小同时间）：留着
        Assert.Equal(2, VaultTraces.SweepThumbnails(cache, [moved], keepId: id => id == 12));
        Assert.Equal(["11_" + other.ToString("x16") + "_320.jpg", "12_" + stamp.ToString("x16") + "_320.jpg"],
            Directory.GetFiles(cache, "*", SearchOption.AllDirectories).Select(Path.GetFileName).Order());

        // 临时导出：以原文件名开头的（加后缀的也算），「IMG_10」不算
        var share = _dir.File("share");
        foreach (var n in new[] { @"share\t1\IMG_1.jpg", @"share\t1\IMG_1 (2).jpg", @"share\t2\img_1_导出.jpg", @"share\t2\IMG_10.jpg" })
            _dir.Write(n, [1]);
        Assert.Equal(3, VaultTraces.SweepTempExports([share, _dir.File("drag-missing")], [moved]));
        Assert.Equal(["IMG_10.jpg"], Directory.GetFiles(share, "*", SearchOption.AllDirectories).Select(Path.GetFileName));

        // 日志：完整路径（不分大小写，sidecar 路径整个换掉），别的照片不动
        _dir.Write(@"logs\sidecar.log", System.Text.Encoding.UTF8.GetBytes(
            "写不进去 c:\\pics\\img_1.heic.smartphoto.json\n读不了 C:\\Pics\\IMG_1.HEIC\n别的 C:\\Pics\\IMG_10.HEIC\n"));
        _dir.Write(@"logs\import.log", System.Text.Encoding.UTF8.GetBytes("没有相关的\n"));
        Assert.Equal(1, VaultTraces.ScrubLogs([_dir.File(@"logs\sidecar.log"), _dir.File(@"logs\import.log"), _dir.File(@"logs\none.log")], [moved.Path, moved.Path + ".smartphoto.json"]));
        var log = File.ReadAllText(_dir.File(@"logs\sidecar.log"));
        Assert.DoesNotContain("IMG_1.HEIC", log, StringComparison.OrdinalIgnoreCase);
        Assert.Contains("IMG_10.HEIC", log);
        Assert.Equal(2, log.Split(VaultTraces.Placeholder).Length - 1);
        Assert.False(File.Exists(_dir.File(@"logs\sidecar.log.tmp")));
    }

    [Fact]
    public async Task MoveIn_RawPlusJpeg_IsOneEntry()
    {
        await InitAsync();
        await Mover().MoveInAsync([IdOf("IMG_0001.JPG"), IdOf("IMG_0003.JPG")], null, CancellationToken.None);
        Assert.Equal(3, _vault.Items.Count);   // 实况一项（视频在里面）+ JPEG + RAW
        var entries = VaultGroups.Group(_vault.Items);
        Assert.Equal(2, entries.Count);         // 界面上只有两项，RAW 不单独显示
        var raw = Assert.Single(entries, e => e.HasRaw);
        Assert.Equal("IMG_0003.JPG", raw.Main.OriginalName);
        Assert.Equal("IMG_0003.CR3", Assert.Single(raw.Companions).OriginalName);
        Assert.Equal(raw.Main.Id, raw.Companions[0].CompanionOf);
        Assert.Equal(2, raw.All.Count);         // 移出 / 删除时一起
    }

    [Fact]
    public void Groups_OldVaultWithoutCompanionOf_PairsBySameFolderAndName()
    {
        VaultItem Item(string id, string path, string format, bool video = false) =>
            new() { Id = id, OriginalName = Path.GetFileName(path), OriginalPath = path, Format = format, IsVideo = video };
        var items = new[]
        {
            Item("a", @"C:\p\IMG_1.JPG", "jpeg"),
            Item("b", @"C:\p\img_1.cr3", "cr3"),   // 大小写不同也算同名
            Item("c", @"C:\other\IMG_1.CR3", "cr3"), // 别的文件夹：单独一项
            Item("d", @"C:\p\IMG_2.NEF", "nef"),     // 只有 RAW：单独一项
            Item("e", @"C:\p\IMG_3.MP4", "mp4", video: true),
            Item("f", @"C:\p\IMG_3.CR3", "cr3"),     // 同名的是视频：不配
        };
        var entries = VaultGroups.Group(items);
        Assert.Equal("a,c,d,e,f", string.Join(",", entries.Select(e => e.Main.Id)));   // 顺序不变
        Assert.Equal("b", Assert.Single(entries[0].Companions).Id);
        Assert.True(entries[0].HasRaw);
        Assert.All(entries.Skip(1), e => Assert.Empty(e.Companions));
    }

    [Fact]
    public async Task MoveOut_RestoresBytesSidecarAndPairs()
    {
        await InitAsync();
        var before = Directory.GetFiles(_lib).ToDictionary(Path.GetFileName, File.ReadAllBytes);
        // 文件时间要还原：没有拍摄时间的视频按它排日子（docs/design/private-album.md 第二轮记录）
        var oldTime = new DateTime(2019, 5, 6, 7, 8, 9, DateTimeKind.Utc);
        foreach (var f in Directory.GetFiles(_lib)) { File.SetLastWriteTimeUtc(f, oldTime); File.SetCreationTimeUtc(f, oldTime); }
        _db.SetFavorite(IdOf("IMG_0002.JPG"), true);
        await Mover().MoveInAsync([IdOf("IMG_0001.JPG"), IdOf("IMG_0002.JPG"), IdOf("IMG_0003.JPG")], null, CancellationToken.None);

        var result = await Mover().MoveOutAsync(_vault.Items, _dir.File("restored"), null, CancellationToken.None);
        Assert.Equal(4, result.Done);
        Assert.Empty(_vault.Items);
        Assert.Empty(Directory.GetFiles(Path.Combine(_vault.Root, "items")));
        foreach (var (name, bytes) in before)
        {
            Assert.Equal(bytes, File.ReadAllBytes(Lib(name)));
            Assert.Equal(oldTime, File.GetLastWriteTimeUtc(Lib(name)));   // 照片、实况视频、RAW 都还原
            Assert.Equal(oldTime, File.GetCreationTimeUtc(Lib(name)));
        }
        Assert.True(File.Exists(SidecarFile.PathFor(Lib("IMG_0002.JPG"))));
        Assert.Empty(Directory.GetFiles(_lib, ".*", SearchOption.TopDirectoryOnly));   // 没有留下临时文件

        // 扫描后回到图库：实况、RAW+JPEG 又配上，收藏还在
        await _scanner.ScanAsync();
        var tl = TimelineIndex.Load(_db);
        Assert.Equal("IMG_0001.JPG,IMG_0002.JPG,IMG_0003.JPG,IMG_0004.JPG", Names(tl));
        Assert.True(tl.Photos.Single(p => p.RelativePath == "IMG_0001.JPG").IsLive);
        Assert.True(tl.Photos.Single(p => p.RelativePath == "IMG_0003.JPG").HasRaw);
        Assert.True(tl.Photos.Single(p => p.RelativePath == "IMG_0002.JPG").IsFavorite);
    }

    [Fact]
    public async Task MoveOut_NameTaken_GetsSuffix_FolderGone_UsesFallback()
    {
        await InitAsync();
        await Mover().MoveInAsync([IdOf("IMG_0001.JPG")], null, CancellationToken.None);
        File.WriteAllBytes(Lib("IMG_0001.JPG"), [1]);   // 同名的新文件
        var result = await Mover().MoveOutAsync(_vault.Items, _dir.File("restored"), null, CancellationToken.None);
        Assert.Equal([Lib("IMG_0001 (1).JPG"), Lib("IMG_0001 (1).MOV")], result.RestoredPaths);

        Assert.Equal(("x\\a.jpg", (string?)null), VaultMover.FreeNames("x", "a.jpg", null));
    }

    [Fact]
    public async Task MoveOut_LeftoverSidecarAtOldName_SkipsThatName_KeepsFavorite()
    {
        await InitAsync();
        _db.SetFavorite(IdOf("IMG_0002.JPG"), true);
        await Mover().MoveInAsync([IdOf("IMG_0002.JPG")], null, CancellationToken.None);
        // 原来的位置留着一个读不懂的 sidecar（别的程序写的、坏了）：照片放这个名字的话收藏写不回去
        var leftover = SidecarFile.PathFor(Lib("IMG_0002.JPG"));
        File.WriteAllText(leftover, "not json");

        var result = await Mover().MoveOutAsync(_vault.Items, _dir.File("restored"), null, CancellationToken.None);
        Assert.Equal(1, result.Done);
        Assert.Equal([Lib("IMG_0002 (1).JPG")], result.RestoredPaths);
        Assert.Equal("not json", File.ReadAllText(leftover));   // 不碰别人的
        Assert.True(File.Exists(SidecarFile.PathFor(Lib("IMG_0002 (1).JPG"))));
    }

    [Fact]
    public async Task SecureDelete_LeavesNoPathInDatabaseFile()
    {
        await InitAsync();
        long id = IdOf("IMG_0002.JPG");
        _db.SetFavorite(id, true);
        var src = _db.GetVaultSource(id)!;
        Assert.True(_db.SaveOcr(id, src.FileSize, src.MTimeTicks, "ja", Core.Ocr.OcrState.Done, "SECRETWORDXYZ 機密", null, [], DateTime.UtcNow));
        var result = await Mover().MoveInAsync([id], null, CancellationToken.None);
        Assert.True(result.DatabaseScrubbed);
        SqliteConnection.ClearAllPools();
        var bytes = File.ReadAllBytes(_db.DatabasePath);
        var wal = _db.DatabasePath + "-wal";
        var all = File.Exists(wal) ? [.. bytes, .. File.ReadAllBytes(wal)] : bytes;
        Assert.Equal(-1, all.AsSpan().IndexOf("SECRETWORD"u8));
        Assert.Equal(-1, all.AsSpan().IndexOf("ETW"u8));                         // 全文索引的三字片段
        Assert.Equal(-1, all.AsSpan().IndexOf("機密"u8));
        int at = all.AsSpan().IndexOf("IMG_0002"u8);
        if (at >= 0)
        {
            var where = $"page {at / 4096 + 1} type {all[(at / 4096) * 4096 + (at < 4096 ? 100 : 0)]}";
            Assert.Fail($"found at {at} (db {bytes.Length}, wal {all.Length - bytes.Length}) in {where}: " +
                System.Text.Encoding.ASCII.GetString(all, Math.Max(0, at - 60), 120).Replace('\0', '.'));
        }
        Assert.NotEqual(-1, all.AsSpan().IndexOf("IMG_0004"u8));   // 别的还在（确认查找方法本身没问题）
    }

    /// <summary>
    /// 第三轮在应用里发现：照片以前改过名，扫描只把旧记录标成 is_deleted、一直留着（旧文件名、位置都在）。
    /// 移进私密相册时一起删掉；图库里看得到的、大小时间碰巧一样的副本不动。
    /// </summary>
    [Fact]
    public async Task MoveIn_RenamedEarlier_OldRecordGoesToo()
    {
        await InitAsync();
        File.Move(Lib("IMG_0002.JPG"), Lib("OLDSECRETNAME_0002.JPG"));   // 先让旧名字进图库
        await _scanner.ScanAsync();
        File.Move(Lib("OLDSECRETNAME_0002.JPG"), Lib("NEW_0002.JPG"));   // 再改名：旧记录标成已删除
        File.Copy(Lib("NEW_0002.JPG"), Lib("COPY_0002.JPG"));
        File.SetLastWriteTimeUtc(Lib("COPY_0002.JPG"), File.GetLastWriteTimeUtc(Lib("NEW_0002.JPG")));   // 同大小同时间的副本
        await _scanner.ScanAsync();
        var wal = _db.DatabasePath + "-wal";
        byte[] DbBytes() => [.. ReadShared(_db.DatabasePath), .. (File.Exists(wal) ? ReadShared(wal) : [])];
        Assert.NotEqual(-1, DbBytes().AsSpan().IndexOf("OLDSECRETNAME"u8));   // 旧记录还在（is_deleted）

        var result = await Mover().MoveInAsync([IdOf("NEW_0002.JPG")], null, CancellationToken.None);
        Assert.True(result.DatabaseScrubbed);
        SqliteConnection.ClearAllPools();
        var all = DbBytes();
        Assert.Equal(-1, all.AsSpan().IndexOf("OLDSECRETNAME"u8));
        Assert.Equal(-1, all.AsSpan().IndexOf("NEW_0002"u8));
        Assert.True(File.Exists(Lib("COPY_0002.JPG")));
        Assert.NotNull(_db.IdOfPath(Lib("COPY_0002.JPG")));   // 看得到的副本还在图库里
    }

    /// <summary>
    /// 第三轮在应用里发现：后台（补缩略图、文字识别、重复分析）开着读事务时，VACUUM 照样成功（WAL 模式下读不挡写），
    /// 但 wal_checkpoint(TRUNCATE) 做不完——它不抛异常，只在结果里报 busy。主文件里还是删之前的旧页，路径都在。
    /// 这时要报「没清成」（下次启动再清），读事务结束后再清就干净了。
    /// </summary>
    [Fact]
    public async Task Scrub_WithReaderOpen_ReportsNotDone_ThenCleansAfterwards()
    {
        await InitAsync();
        long id = IdOf("IMG_0002.JPG");
        using (var c = new SqliteConnection($"Data Source={_db.DatabasePath}"))   // 让路径先进主文件
        {
            c.Open();
            using var cp = c.CreateCommand();
            cp.CommandText = "PRAGMA wal_checkpoint(TRUNCATE);";
            cp.ExecuteNonQuery();
        }
        Assert.NotEqual(-1, ReadShared(_db.DatabasePath).AsSpan().IndexOf("IMG_0002"u8));

        VaultMoveResult result;
        using (var reader = new SqliteConnection($"Data Source={_db.DatabasePath}"))
        {
            reader.Open();
            using var tx = reader.BeginTransaction(deferred: true);
            using (var q = reader.CreateCommand())
            {
                q.Transaction = tx;
                q.CommandText = "SELECT COUNT(*) FROM photos;";   // 读事务开着
                q.ExecuteScalar();
            }
            result = await Mover().MoveInAsync([id], null, CancellationToken.None);
            Assert.False(result.DatabaseScrubbed);   // 不能谎报「清干净了」
        }
        Assert.Equal(1, result.Done);

        Assert.True(_db.ScrubFreeSpace());           // 读事务结束后（应用里是下次启动）
        SqliteConnection.ClearAllPools();
        var wal = _db.DatabasePath + "-wal";
        byte[] all = [.. ReadShared(_db.DatabasePath), .. (File.Exists(wal) ? ReadShared(wal) : [])];
        Assert.Equal(-1, all.AsSpan().IndexOf("IMG_0002"u8));
    }
}
