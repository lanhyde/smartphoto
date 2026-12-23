using Microsoft.Data.Sqlite;
using SmartPhoto.Core;
using SmartPhoto.Core.Backup;
using SmartPhoto.Core.Storage;
using SmartPhoto.Tests.Support;

namespace SmartPhoto.Tests;

/// <summary>从备份恢复（docs/design/backup.md 第 4 节）：计划、从包里拿出来、合并用户数据。</summary>
public sealed class RestoreTests : IDisposable
{
    private readonly TempDir _dir = new();
    private static readonly DateTime Now = new(2026, 12, 12, 1, 0, 0, DateTimeKind.Utc);

    public void Dispose() => _dir.Dispose();

    private string WriteFile(string rel, int size, byte seed = 1)
    {
        var data = new byte[size];
        for (int i = 0; i < size; i++) data[i] = (byte)(seed + i * 7);
        return _dir.Write(rel, data);
    }

    private static BackupEntry Photo(long id, string label, string originalFolder, string rel, long size = 100, string? fp = null, bool deleted = false, long mtime = 1000) => new()
    {
        Source = Path.Combine(originalFolder, rel), Entry = $"照片/{label}/{rel.Replace('\\', '/')}", Archive = "a.zip",
        Size = size, MTime = mtime, Fp = fp, Kind = BackupFileKind.Photo, PhotoId = id, Deleted = deleted,
    };

    private static BackupCandidate Cand(long id, string folderPath, string rel, long size, byte[]? fp) =>
        new(id, 1, folderPath, rel, size, 1, fp, new DateTime(2019, 1, 1), false);

    // ---------------- 计划 ----------------

    [Fact]
    public void Folders_GroupByLabel_WithOriginalPath()
    {
        var m = new BackupManifest
        {
            Entries =
            [
                Photo(1, "E_Belinda_个人文件", @"E:\Belinda\个人文件", @"2019\a.jpg", 10),
                Photo(2, "E_Belinda_个人文件", @"E:\Belinda\个人文件", @"2019\b.jpg", 20, deleted: true),
                Photo(3, "C_Pics", @"C:\Pics", @"x.jpg", 30),
            ],
        };
        var f = RestorePlanner.Folders(m);
        Assert.Equal(["C_Pics", "E_Belinda_个人文件"], f.Select(x => x.Label));
        Assert.Equal(@"E:\Belinda\个人文件", f[1].OriginalPath);
        Assert.Equal((1, 10L, 1), (f[1].Files, f[1].Bytes, f[1].DeletedFiles));
    }

    [Fact]
    public void Plan_ToFolder_SkipsInLibraryAndDeleted_SidecarFollowsPhoto()
    {
        var fp = new byte[] { 1, 2, 3 };
        var m = new BackupManifest
        {
            Entries =
            [
                Photo(1, "L", @"E:\Lib", @"2019\a.jpg", 10),
                new BackupEntry { Source = @"E:\Lib\2019\a.jpg.smartphoto.json", Entry = "照片/L/2019/a.jpg.smartphoto.json", Archive = "a.zip", Size = 5, Kind = BackupFileKind.Sidecar, PhotoId = 1 },
                Photo(2, "L", @"E:\Lib", @"2019\b.jpg", 20, fp: "010203"),
                new BackupEntry { Source = @"E:\Lib\2019\b.jpg.smartphoto.json", Entry = "照片/L/2019/b.jpg.smartphoto.json", Archive = "a.zip", Size = 5, Kind = BackupFileKind.Sidecar, PhotoId = 2 },
                Photo(3, "L", @"E:\Lib", @"2019\gone.jpg", 30, deleted: true),
            ],
        };
        var target = _dir.File("restored");
        var plan = RestorePlanner.Plan(_dir.Path, m, new RestoreOptions(RestoreTargetMode.Folder, target),
            [Cand(77, @"D:\Now", "b.jpg", 20, fp)], null, null);

        var a = plan.Items.Single(i => i.Entry.PhotoId == 1 && i.Entry.Kind == BackupFileKind.Photo);
        Assert.Equal(Path.Combine(target, @"L\2019\a.jpg"), a.Target);
        Assert.Equal(RestoreAction.Copy, a.Action);
        var b = plan.Items.Single(i => i.Entry.PhotoId == 2 && i.Entry.Kind == BackupFileKind.Photo);
        Assert.Equal((RestoreAction.InLibrary, 77L), (b.Action, b.CurrentPhotoId));
        Assert.DoesNotContain(plan.Items, i => i.Entry.PhotoId == 3);   // 已删除的默认不恢复
        // sidecar 只跟着要拷的照片
        Assert.Equal(Path.Combine(target, @"L\2019\a.jpg.smartphoto.json"), Assert.Single(plan.Items, i => i.Entry.Kind == BackupFileKind.Sidecar).Target);
        Assert.Equal([Path.Combine(target, "L")], plan.LibraryRoots);
        Assert.Equal((1, 1), (plan.PhotosToCopy, plan.PhotosInLibrary));

        var withDeleted = RestorePlanner.Plan(_dir.Path, m, new RestoreOptions(RestoreTargetMode.Folder, target, IncludeDeleted: true), [], null, null);
        Assert.Contains(withDeleted.Items, i => i.Entry.PhotoId == 3);
        // 没有指纹也认：文件名 + 大小 + 修改时间一样
        var byName = RestorePlanner.Plan(_dir.Path, m, new RestoreOptions(RestoreTargetMode.Folder, target),
            [new BackupCandidate(88, 1, @"D:\Now", @"x\A.JPG", 10, 1000, null, new DateTime(2019, 1, 1), false)], null, null);
        Assert.Equal((RestoreAction.InLibrary, 88L), byName.Items.Where(i => i.Entry.PhotoId == 1 && i.Entry.Kind == BackupFileKind.Photo).Select(i => (i.Action, i.CurrentPhotoId)).Single());
        var onlyOther = RestorePlanner.Plan(_dir.Path, m, new RestoreOptions(RestoreTargetMode.Folder, target, Labels: new HashSet<string> { "X" }), [], null, null);
        Assert.Empty(onlyOther.Items);
    }

    [Fact]
    public void Plan_Original_RenamesConflict_KeepsLivePairTogether_AndRecognisesAlreadyRestored()
    {
        var lib = _dir.File("lib");
        var heic = WriteFile(@"lib\IMG_1.HEIC", 50);   // 同名不同内容
        var done = WriteFile(@"lib\IMG_2.JPG", 40);    // 上次恢复过的：大小、修改时间一样
        File.SetLastWriteTimeUtc(done, new DateTime(2020, 1, 1, 0, 0, 0, DateTimeKind.Utc));
        var m = new BackupManifest
        {
            Entries =
            [
                Photo(1, "L", lib, "IMG_1.HEIC", 60),
                Photo(2, "L", lib, "IMG_1.MOV", 70),
                Photo(3, "L", lib, "IMG_2.JPG", 40, mtime: new DateTime(2020, 1, 1, 0, 0, 0, DateTimeKind.Utc).Ticks),
            ],
        };
        var plan = RestorePlanner.Plan(_dir.Path, m, new RestoreOptions(RestoreTargetMode.Original), [], null, null);
        var items = plan.Items.ToDictionary(i => i.Entry.PhotoId!.Value);
        Assert.Equal((RestoreAction.CopyRenamed, Path.Combine(lib, "IMG_1 (恢复).HEIC")), (items[1].Action, items[1].Target));
        Assert.Equal((RestoreAction.CopyRenamed, Path.Combine(lib, "IMG_1 (恢复).MOV")), (items[2].Action, items[2].Target));
        Assert.Equal(RestoreAction.AlreadyThere, items[3].Action);
        Assert.Equal(2, plan.PhotosRenamed);

        File.WriteAllBytes(Path.Combine(lib, "IMG_1 (恢复).MOV"), [1]);
        var again = RestorePlanner.Plan(_dir.Path, m, new RestoreOptions(RestoreTargetMode.Original), [], null, null);
        Assert.Equal(Path.Combine(lib, "IMG_1 (恢复 2).HEIC"), again.Items.Single(i => i.Entry.PhotoId == 1).Target);
    }

    [Fact]
    public void Plan_VaultNotRestoredOverAnExistingOne_LutKeepsExisting()
    {
        var m = new BackupManifest
        {
            Entries =
            [
                new BackupEntry { Source = "x", Entry = "SmartPhoto/private/vault.json", Archive = "a.zip", Size = 3, Kind = BackupFileKind.Vault },
                new BackupEntry { Source = "y", Entry = "SmartPhoto/luts/film.cube", Archive = "a.zip", Size = 3, Kind = BackupFileKind.Lut },
                new BackupEntry { Source = "z", Entry = "SmartPhoto/luts/new.cube", Archive = "a.zip", Size = 3, Kind = BackupFileKind.Lut },
            ],
        };
        WriteFile(@"vault\vault.json", 3);
        WriteFile(@"luts\film.cube", 3);
        var opts = new RestoreOptions(RestoreTargetMode.Original);
        var plan = RestorePlanner.Plan(_dir.Path, m, opts, [], _dir.File("luts"), _dir.File("vault"));
        Assert.DoesNotContain(plan.Items, i => i.Entry.Kind == BackupFileKind.Vault);
        Assert.True(RestorePlanner.VaultSkipped(plan, opts));
        Assert.Equal(RestoreAction.KeepExisting, plan.Items.Single(i => i.Entry.Entry.EndsWith("film.cube")).Action);
        Assert.Equal(RestoreAction.Copy, plan.Items.Single(i => i.Entry.Entry.EndsWith("new.cube")).Action);

        var fresh = RestorePlanner.Plan(_dir.Path, m, opts, [], _dir.File("luts"), _dir.File("vault2"));
        Assert.Equal(Path.Combine(_dir.File("vault2"), "vault.json"), fresh.Items.Single(i => i.Entry.Kind == BackupFileKind.Vault).Target);
    }

    // ---------------- 拿出来 ----------------

    /// <summary>做一个真的备份：两张照片 + 一个 sidecar + 数据库快照，分成两个包。</summary>
    private (string BackupFolder, BackupManifest Manifest, string[] Originals) MakeBackup()
    {
        var lib = _dir.File("lib");
        var a = WriteFile(@"lib\2019\a.jpg", 5000, 3);
        var b = WriteFile(@"lib\2019\b.jpg", 7000, 5);
        var side = WriteFile(@"lib\2019\a.jpg.smartphoto.json", 50, 9);
        var dbFile = WriteFile("snap.db", 300, 11);
        File.SetLastWriteTimeUtc(a, new DateTime(2019, 3, 4, 5, 6, 7, DateTimeKind.Utc));
        BackupFile Of(string p, BackupFileKind kind, long id) =>
            new(p, "照片/L/" + Path.GetRelativePath(lib, p).Replace('\\', '/'), new FileInfo(p).Length, new FileInfo(p).LastWriteTimeUtc.Ticks, null, kind, id);
        var files = new List<BackupFile>
        {
            new(BackupFile.DatabaseSource, BackupFile.DatabaseEntry, 300, 1, null, BackupFileKind.Database),
            Of(a, BackupFileKind.Photo, 1), Of(side, BackupFileKind.Sidecar, 1), Of(b, BackupFileKind.Photo, 2),
        };
        var folder = _dir.File("backup");
        BackupRunner.Run(folder, null, BackupPlanner.Plan(null, files), 8000, Now, dbFile);
        return (folder, BackupManifest.Load(folder)!, [a, b, side]);
    }

    [Fact]
    public void Run_ExtractsFiles_WithOriginalTimes_AndDatabase()
    {
        var (folder, m, originals) = MakeBackup();
        Assert.True(m.Archives.Count >= 2);
        var target = _dir.File("restored");
        var plan = RestorePlanner.Plan(folder, m, new RestoreOptions(RestoreTargetMode.Folder, target), [], null, null);
        var progress = new List<RestoreProgress>();
        var result = RestoreRunner.Run(plan, _dir.File("restored-db.db"), new SyncProgress<RestoreProgress>(progress.Add));

        Assert.Empty(result.Failed);
        Assert.Equal(3, result.Copied.Count);
        Assert.True(result.DatabaseExtracted);
        Assert.Equal(File.ReadAllBytes(_dir.File("snap.db")), File.ReadAllBytes(_dir.File("restored-db.db")));
        foreach (var (orig, rel) in originals.Zip([@"L\2019\a.jpg", @"L\2019\b.jpg", @"L\2019\a.jpg.smartphoto.json"]))
        {
            var restored = Path.Combine(target, rel);
            Assert.Equal(File.ReadAllBytes(orig), File.ReadAllBytes(restored));
            Assert.Equal(File.GetLastWriteTimeUtc(orig), File.GetLastWriteTimeUtc(restored));
        }
        Assert.Equal(progress[^1].BytesTotal, progress[^1].BytesDone);

        // 再恢复一次：都认出来，不再拷
        var again = RestorePlanner.Plan(folder, m, new RestoreOptions(RestoreTargetMode.Folder, target), [], null, null);
        Assert.Equal(0, again.PhotosToCopy);
        Assert.All(again.Photos, i => Assert.Equal(RestoreAction.AlreadyThere, i.Action));
    }

    [Fact]
    public void Run_CorruptEntryAndMissingArchive_AreReported_OthersRestored()
    {
        var (folder, m, _) = MakeBackup();
        var bEntry = m.Entries.Single(e => e.PhotoId == 2 && e.Kind == BackupFileKind.Photo);
        var aEntry = m.Entries.Single(e => e.PhotoId == 1 && e.Kind == BackupFileKind.Photo);
        Assert.NotEqual(aEntry.Archive, bEntry.Archive);

        // 把 a.jpg 在包里的数据改坏一个字节（只存储，原样能找到）
        var aZip = Path.Combine(folder, aEntry.Archive);
        var bytes = File.ReadAllBytes(aZip);
        var original = File.ReadAllBytes(_dir.File(@"lib\2019\a.jpg"));
        int at = bytes.AsSpan().IndexOf(original.AsSpan(0, 64));
        Assert.True(at > 0);
        bytes[at + 100] ^= 0xFF;
        File.WriteAllBytes(aZip, bytes);
        File.Delete(Path.Combine(folder, bEntry.Archive));

        var target = _dir.File("restored");
        var plan = RestorePlanner.Plan(folder, m, new RestoreOptions(RestoreTargetMode.Folder, target), [], null, null);
        Assert.Contains(bEntry.Archive, plan.MissingArchives);
        var result = RestoreRunner.Run(plan, null);
        var failed = result.Failed.ToDictionary(f => f.Item.Entry.Entry, f => f.Reason);
        Assert.Contains("已损坏", failed[aEntry.Entry]);
        Assert.Contains("缺少", failed[bEntry.Entry]);
        Assert.False(File.Exists(Path.Combine(target, @"L\2019\a.jpg")));
        Assert.Empty(Directory.GetFiles(target, "*" + RestoreRunner.TempSuffix, SearchOption.AllDirectories));
        Assert.Contains(result.Copied, i => i.Entry.Kind == BackupFileKind.Sidecar);
    }

    [Fact]
    public void Run_Cancelled_LeavesNoTempFile()
    {
        var (folder, m, _) = MakeBackup();
        var target = _dir.File("restored");
        var plan = RestorePlanner.Plan(folder, m, new RestoreOptions(RestoreTargetMode.Folder, target), [], null, null);
        using var cts = new CancellationTokenSource();
        Assert.ThrowsAny<OperationCanceledException>(() =>
            RestoreRunner.Run(plan, null, new SyncProgress<RestoreProgress>(p => { if (p.BytesDone > 1000) cts.Cancel(); }), cts.Token));
        Assert.Empty(Directory.GetFiles(_dir.Path, "*" + RestoreRunner.TempSuffix, SearchOption.AllDirectories));
    }

    // ---------------- 合并用户数据 ----------------

    private static void Sql(LibraryDatabase db, string sql, params (string, object)[] args)
    {
        using var conn = new SqliteConnection($"Data Source={db.DatabasePath};Pooling=False");
        conn.Open();
        using var cmd = conn.CreateCommand();
        cmd.CommandText = sql;
        foreach (var (k, v) in args) cmd.Parameters.AddWithValue(k, v);
        cmd.ExecuteNonQuery();
    }

    private static object? Scalar(LibraryDatabase db, string sql)
    {
        using var conn = new SqliteConnection($"Data Source={db.DatabasePath};Pooling=False");
        conn.Open();
        using var cmd = conn.CreateCommand();
        cmd.CommandText = sql;
        return cmd.ExecuteScalar();
    }

    private static long[] AddPhotos(LibraryDatabase db, string folderPath, params string[] rels)
    {
        long folder = db.AddFolder(folderPath).Id;
        var meta = new PhotoMetadata { TakenAt = new DateTime(2019, 5, 1), TakenAtSource = TakenAtSource.ExifOriginal };
        db.UpsertPhotos([.. rels.Select(r => new PhotoFileRecord(folder, r, 10, new DateTime(2020, 1, 1, 0, 0, 0, DateTimeKind.Utc), "jpg", meta, 1))]);
        var ids = db.GetPhotoIdsByPath(rels.Select(r => Path.Combine(folderPath, r)));
        return [.. rels.Select(r => ids[Path.Combine(folderPath, r)])];
    }

    private static long Face(LibraryDatabase db, long photo, double x, long? person)
    {
        Sql(db, "INSERT OR IGNORE INTO face_scans(photo_id, version, state, done_at) VALUES ($p, 3, 1, 1);", ("$p", photo));
        Sql(db, "INSERT INTO faces(photo_id, kind, x, y, w, h, score, sharpness, groupable, embedding, person_id) VALUES ($p, 0, $x, 0.1, 0.2, 0.2, 0.9, 1, 1, x'00', $person);",
            ("$p", photo), ("$x", x), ("$person", (object?)person ?? DBNull.Value));
        return (long)Scalar(db, "SELECT MAX(id) FROM faces;")!;
    }

    private static long Person(LibraryDatabase db, string? name)
    {
        Sql(db, "INSERT INTO persons(kind, name, created_at) VALUES (0, $n, 5);", ("$n", (object?)name ?? DBNull.Value));
        return (long)Scalar(db, "SELECT MAX(id) FROM persons;")!;
    }

    [Fact]
    public void Merge_UserData_Albums_People()
    {
        // 备份时的图库
        var old = new LibraryDatabase(_dir.File(@"old\library.db"));
        var (a, b, c, d) = AddPhotos(old, @"E:\Old", "a.jpg", "b.jpg", "c.jpg", "d.jpg") switch { var x => (x[0], x[1], x[2], x[3]) };
        old.SetFavorite(a, true);
        old.SetUserLocation([a], (35.5, 139.5));
        Sql(old, "INSERT INTO edits(photo_id, version, recipe_json, recipe_hash, updated_at) VALUES ($p, 1, '{\"v\":1}', 'h1', 1);", ("$p", b));
        old.SetFavorite(d, true);
        long trip = old.CreateAlbum("旅行");
        old.AddToAlbum(trip, [a, b]);
        long solo = old.CreateAlbum("只在备份里");
        old.AddToAlbum(solo, [c]);
        long ming = Person(old, "小明"), hong = Person(old, "小红");
        Face(old, a, 0.1, ming);
        Face(old, c, 0.5, hong);
        old.WriteBackupSnapshot(_dir.File("snap.db"));

        // 现在的图库：a、b、c、d 都恢复成了新的 id；d 现在已经取消了收藏（有自己的用户数据）
        var now = new LibraryDatabase(_dir.File(@"now\library.db"));
        var (na, nb, nc, nd) = AddPhotos(now, @"F:\New", "a.jpg", "b.jpg", "c.jpg", "d.jpg") switch { var x => (x[0], x[1], x[2], x[3]) };
        now.SetFavorite(nd, true);
        now.SetFavorite(nd, false);
        long nowTrip = now.CreateAlbum("旅行");
        // c 现在已经识别过人脸：同一位置，在一个没名字的人物里
        long unnamed = Person(now, null);
        Face(now, nc, 0.51, unnamed);

        Assert.Null(now.PrepareBackupDatabase(_dir.File("snap.db")));
        var r = now.MergeFromBackup(_dir.File("snap.db"), new Dictionary<long, long> { [a] = na, [b] = nb, [c] = nc, [d] = nd });

        Assert.Equal(1, r.PhotosWithUserData);   // a（d 现在有自己的用户数据，不动）
        Assert.Equal(1L, Scalar(now, $"SELECT is_favorite FROM photos WHERE id = {na};"));
        Assert.Equal(35.5, Scalar(now, $"SELECT lat FROM photos WHERE id = {na};"));
        Assert.Equal(1L, Scalar(now, $"SELECT sidecar_dirty FROM photos WHERE id = {na};"));   // 会写出 sidecar
        Assert.Equal(0L, Scalar(now, $"SELECT is_favorite FROM photos WHERE id = {nd};"));
        Assert.Equal(1, r.Edits);
        Assert.Equal("h1", Scalar(now, $"SELECT recipe_hash FROM edits WHERE photo_id = {nb};"));

        Assert.Equal(1, r.AlbumsCreated);
        Assert.Equal(3, r.AlbumPhotos);
        Assert.Equal(2L, Scalar(now, $"SELECT COUNT(*) FROM album_photos WHERE album_id = {nowTrip};"));   // 同名合并
        Assert.Equal(1L, Scalar(now, "SELECT COUNT(*) FROM albums WHERE name = '只在备份里';"));

        // a 现在没识别过：人脸和「小明」整个拿过来；c 识别过：没名字的人物起名「小红」
        Assert.Equal(1, r.FacesCopied);
        Assert.Equal("小明", Scalar(now, $"SELECT p.name FROM faces f JOIN persons p ON p.id = f.person_id WHERE f.photo_id = {na};"));
        Assert.Equal(1L, Scalar(now, $"SELECT COUNT(*) FROM face_scans WHERE photo_id = {na};"));
        Assert.NotNull(Scalar(now, "SELECT cover_face_id FROM persons WHERE name = '小明';"));
        Assert.Equal("小红", Scalar(now, $"SELECT name FROM persons WHERE id = {unnamed};"));

        // 再合并一次：不重复
        var again = now.MergeFromBackup(_dir.File("snap.db"), new Dictionary<long, long> { [a] = na, [b] = nb, [c] = nc, [d] = nd });
        Assert.Equal((0, 0, 0, 0, 0), (again.PhotosWithUserData, again.Edits, again.AlbumsCreated, again.AlbumPhotos, again.FacesCopied));
        Assert.Equal(1L, Scalar(now, "SELECT COUNT(*) FROM persons WHERE name = '小明';"));
    }

    [Fact]
    public void Merge_ExistingNamedPersonIsNotRenamed()
    {
        var old = new LibraryDatabase(_dir.File(@"old\library.db"));
        long a = AddPhotos(old, @"E:\Old", "a.jpg")[0];
        Face(old, a, 0.3, Person(old, "小明"));
        old.WriteBackupSnapshot(_dir.File("snap.db"));

        var now = new LibraryDatabase(_dir.File(@"now\library.db"));
        long na = AddPhotos(now, @"F:\New", "a.jpg")[0];
        long dad = Person(now, "爸爸");
        Face(now, na, 0.3, dad);
        now.MergeFromBackup(_dir.File("snap.db"), new Dictionary<long, long> { [a] = na });
        Assert.Equal("爸爸", Scalar(now, $"SELECT name FROM persons WHERE id = {dad};"));
        Assert.Equal(0L, Scalar(now, "SELECT COUNT(*) FROM persons WHERE name = '小明';"));
    }

    [Fact]
    public void PrepareBackupDatabase_RefusesNewerVersion()
    {
        var old = new LibraryDatabase(_dir.File(@"old\library.db"));
        old.WriteBackupSnapshot(_dir.File("snap.db"));
        SqliteConnection.ClearAllPools();
        using (var conn = new SqliteConnection($"Data Source={_dir.File("snap.db")};Pooling=False"))
        {
            conn.Open();
            using var cmd = conn.CreateCommand();
            cmd.CommandText = "PRAGMA user_version = 999;";
            cmd.ExecuteNonQuery();
        }
        var now = new LibraryDatabase(_dir.File(@"now\library.db"));
        Assert.Contains("更新版本", now.PrepareBackupDatabase(_dir.File("snap.db")));
    }

    private sealed class SyncProgress<T>(Action<T> report) : IProgress<T>
    {
        public void Report(T value) => report(value);
    }
}
