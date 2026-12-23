using System.IO.Compression;
using System.Text;
using Microsoft.Data.Sqlite;
using SmartPhoto.Core;
using SmartPhoto.Core.Backup;
using SmartPhoto.Core.Storage;
using SmartPhoto.Tests.Support;

namespace SmartPhoto.Tests;

/// <summary>照片备份的 Core（docs/design/backup.md 第 8 节）。</summary>
public sealed class BackupTests : IDisposable
{
    private readonly TempDir _dir = new();
    private static readonly DateTime Now = new(2026, 12, 12, 1, 0, 0, DateTimeKind.Utc);

    public void Dispose() => _dir.Dispose();

    private static BackupCandidate Cand(long id, string rel, long folder = 1, string folderPath = @"E:\Belinda\个人文件",
        int year = 2019, bool trashed = false, long size = 100, byte[]? fp = null) =>
        new(id, folder, folderPath, rel, size, 1000 + id, fp, new DateTime(year, 5, 1), trashed);

    private string WriteFile(string rel, int size, byte seed = 1)
    {
        var data = new byte[size];
        for (int i = 0; i < size; i++) data[i] = (byte)(seed + i * 7);
        return _dir.Write(rel, data);
    }

    private static BackupFile FileOf(string path, string entry, string? fp = null, long? id = null)
    {
        var fi = new FileInfo(path);
        return new BackupFile(path, entry, fi.Length, fi.LastWriteTimeUtc.Ticks, fp, BackupFileKind.Photo, id);
    }

    // ---------------- 选文件 ----------------

    [Fact]
    public void FolderLabels_AreFileNameSafe_AndUnique()
    {
        var l = BackupPlanner.FolderLabels([(1, @"E:\Belinda\个人文件"), (2, @"\\nas\photos\"), (3, @"E:\Belinda\个人文件\"), (4, @"C:\")]);
        Assert.Equal("E_Belinda_个人文件", l[1]);
        Assert.Equal("nas_photos", l[2]);
        Assert.Equal("E_Belinda_个人文件_3", l[3]);
        Assert.Equal("C", l[4]);
    }

    [Fact]
    public void Select_SkipsTrash_FiltersYears_BringsCompanions()
    {
        var c = new[]
        {
            Cand(1, @"2019\IMG_0001.HEIC"),
            Cand(2, @"2019\IMG_0001.MOV"),              // 实况照片的视频部分
            Cand(3, @"2019\IMG_0002.JPG", trashed: true),
            Cand(4, @"2020\IMG_0003.JPG", year: 2020),
            Cand(5, @"2020\IMG_0003.CR2", year: 2021),  // RAW：日期读得不一样也跟着 JPG
        };
        var all = BackupPlanner.Select(c, BackupSelection.All);
        Assert.Equal([1L, 2, 4, 5], all.Select(f => f.PhotoId!.Value));
        Assert.Equal("照片/E_Belinda_个人文件/2019/IMG_0001.HEIC", all[0].Entry);
        Assert.Equal(@"E:\Belinda\个人文件\2019\IMG_0001.HEIC", all[0].Source);

        Assert.Equal([1L, 2, 3], BackupPlanner.Select(c, new BackupSelection(Years: new HashSet<int> { 2019 }, IncludeTrash: true)).Select(f => f.PhotoId!.Value));
        Assert.Equal([4L, 5], BackupPlanner.Select(c, new BackupSelection(PhotoIds: new HashSet<long> { 4 })).Select(f => f.PhotoId!.Value));
        Assert.Equal([1L, 2], BackupPlanner.Select(c, new BackupSelection(PhotoIds: new HashSet<long> { 2 })).Select(f => f.PhotoId!.Value));
    }

    [Fact]
    public void Select_WritesFingerprintAsHex()
    {
        var f = BackupPlanner.Select([Cand(1, "a.jpg", fp: [0xAB, 0x01])], BackupSelection.All).Single();
        Assert.Equal("ab01", f.Fp);
    }

    [Fact]
    public void WithSidecars_AddsTheOnesThatExist()
    {
        var photos = BackupPlanner.Select([Cand(1, "a.jpg"), Cand(2, "b.jpg")], BackupSelection.All);
        var all = BackupPlanner.WithSidecars(photos, p => p.EndsWith(@"a.jpg.smartphoto.json") ? (42, 7) : null);
        Assert.Equal(3, all.Count);
        Assert.Equal(BackupFileKind.Sidecar, all[1].Kind);
        Assert.Equal("照片/E_Belinda_个人文件/a.jpg.smartphoto.json", all[1].Entry);
        Assert.Equal(42, all[1].Size);
        Assert.Equal(1, all[1].PhotoId);
    }

    [Fact]
    public void FromDirectory_ListsFilesUnderPrefix()
    {
        WriteFile(@"luts\a.cube", 10);
        WriteFile(@"luts\sub\b.cube", 20);
        var files = BackupPlanner.FromDirectory(_dir.File("luts"), "SmartPhoto/luts", BackupFileKind.Lut);
        Assert.Equal(["SmartPhoto/luts/a.cube", "SmartPhoto/luts/sub/b.cube"], files.Select(f => f.Entry));
        Assert.Empty(BackupPlanner.FromDirectory(_dir.File("none"), "x", BackupFileKind.Vault));
    }

    // ---------------- 增量 ----------------

    private static BackupManifest Prev(params BackupEntry[] e) => new() { CreatedUtc = Now, Entries = [.. e] };

    private static BackupEntry Entry(string source, long size, long mtime, string? fp = null, string archive = "old-1.zip") =>
        new() { Source = source, Entry = "照片/" + Path.GetFileName(source), Archive = archive, Size = size, MTime = mtime, Fp = fp, Crc = 1 };

    [Fact]
    public void Plan_FirstTime_PacksEverything_DatabaseFirst()
    {
        var files = new[]
        {
            new BackupFile(@"E:\a.jpg", "照片/a.jpg", 10, 1, null, BackupFileKind.Photo),
            new BackupFile(BackupFile.DatabaseSource, BackupFile.DatabaseEntry, 5, 1, null, BackupFileKind.Database),
        };
        var plan = BackupPlanner.Plan(null, files);
        Assert.Equal(2, plan.ToPack.Count);
        Assert.Equal(BackupFileKind.Database, plan.ToPack[0].Kind);
        Assert.Equal(15, plan.BytesToPack);
        Assert.Empty(plan.Carried);
    }

    [Fact]
    public void Plan_Increment_UnchangedChangedMovedDeleted()
    {
        var prev = Prev(
            Entry(@"E:\same.jpg", 10, 1),
            Entry(@"E:\changed.jpg", 10, 1),
            Entry(@"E:\old\moved.jpg", 30, 1, fp: "ff"),
            Entry(@"E:\gone.jpg", 40, 1),
            new BackupEntry { Source = BackupFile.DatabaseSource, Entry = BackupFile.DatabaseEntry, Archive = "old-1.zip", Size = 5, Kind = BackupFileKind.Database });
        var files = new[]
        {
            new BackupFile(@"e:\SAME.jpg", "照片/same.jpg", 10, 1, null, BackupFileKind.Photo, 1),   // 路径大小写不一样也算同一个
            new BackupFile(@"E:\changed.jpg", "照片/changed.jpg", 11, 2, null, BackupFileKind.Photo, 2),
            new BackupFile(@"E:\new\moved.jpg", "照片/new/moved.jpg", 30, 9, "ff", BackupFileKind.Photo, 3),
            new BackupFile(@"E:\new.jpg", "照片/new.jpg", 50, 1, null, BackupFileKind.Photo, 4),
            new BackupFile(BackupFile.DatabaseSource, BackupFile.DatabaseEntry, 6, 2, null, BackupFileKind.Database),
        };
        var plan = BackupPlanner.Plan(prev, files);
        Assert.Equal([BackupFile.DatabaseSource, @"E:\changed.jpg", @"E:\new.jpg"], plan.ToPack.Select(f => f.Source));
        Assert.Equal(1, plan.Unchanged);
        Assert.Equal(1, plan.Moved);
        Assert.Equal(1, plan.Deleted);
        Assert.Equal(40, plan.DeletedBytes);

        var moved = plan.Carried.Single(e => e.Fp == "ff");
        Assert.Equal(@"E:\new\moved.jpg", moved.Source);
        Assert.Equal("照片/moved.jpg", moved.Entry);   // 还在旧包里，包里的路径不变
        Assert.Equal(3, moved.PhotoId);
        Assert.True(plan.Carried.Single(e => e.Source == @"E:\gone.jpg").Deleted);
        Assert.DoesNotContain(plan.Carried, e => e.Source == @"E:\changed.jpg");   // 旧的那份不要了
        Assert.DoesNotContain(plan.Carried, e => e.Kind == BackupFileKind.Database);
    }

    [Fact]
    public void Plan_DeletedStaysDeleted_AndComesBackWhenFileReturns()
    {
        var gone = Entry(@"E:\gone.jpg", 40, 1);
        gone.Deleted = true;
        var plan = BackupPlanner.Plan(Prev(gone), []);
        Assert.Equal(0, plan.Deleted);   // 早就标过了，不再算一次
        Assert.True(plan.Carried.Single().Deleted);

        var back = BackupPlanner.Plan(Prev(gone), [new BackupFile(@"E:\gone.jpg", "照片/gone.jpg", 40, 1, null, BackupFileKind.Photo)]);
        Assert.Empty(back.ToPack);
        Assert.False(back.Carried.Single().Deleted);
    }

    [Fact]
    public void NextArchiveName_ContinuesNumbering()
    {
        var local = new DateTime(2026, 12, 12, 10, 0, 0);
        Assert.Equal(("SmartPhoto-2026-12-12", 1), BackupPlanner.NextArchiveName(_dir.Path, local));
        _dir.Write("SmartPhoto-2026-12-12-1.zip", [1]);
        _dir.Write("SmartPhoto-2026-12-12-3.zip", [1]);
        _dir.Write("SmartPhoto-2026-12-11-9.zip", [1]);
        Assert.Equal(("SmartPhoto-2026-12-12", 4), BackupPlanner.NextArchiveName(_dir.Path, local));
    }

    // ---------------- ZIP ----------------

    [Fact]
    public void ZipWriter_RoundTripsThroughZipArchive_AndVerifies()
    {
        var a = WriteFile(@"src\一.jpg", 5000, 3);
        var b = WriteFile(@"src\empty.mov", 0);
        var zip = _dir.File("t.zip");
        IReadOnlyList<ZipWrittenEntry> entries;
        long length;
        using (var w = new ZipStoreWriter(new FileStream(zip, FileMode.Create, FileAccess.ReadWrite)))
        {
            w.AddFile("照片/图库/一.jpg", a, 5000, Now);
            w.AddFile("照片/图库/empty.mov", b, 0, Now);
            w.AddBytes("读我.txt", Encoding.UTF8.GetBytes("你好"), Now);
            w.Finish();
            entries = w.Entries;
            length = w.Position;
        }
        Assert.Equal(new FileInfo(zip).Length, length);
        Assert.Empty(ZipVerifier.Verify(zip, entries, length));

        using var z = ZipFile.OpenRead(zip);
        Assert.Equal(["照片/图库/一.jpg", "照片/图库/empty.mov", "读我.txt"], z.Entries.Select(e => e.FullName));
        using var ms = new MemoryStream();
        using (var s = z.Entries[0].Open()) s.CopyTo(ms);
        Assert.Equal(File.ReadAllBytes(a), ms.ToArray());
        Assert.Equal(entries[0].Crc, z.Entries[0].Crc32);
        Assert.Equal(z.Entries[0].Length, z.Entries[0].CompressedLength);   // 只存储
    }

    [Fact]
    public void ZipVerifier_FindsCorruptedBytes()
    {
        var a = WriteFile(@"src\a.jpg", 3_000_000, 5);   // 跨过 1 MB 的读块
        var b = WriteFile(@"src\b.jpg", 1000, 9);
        var zip = _dir.File("t.zip");
        IReadOnlyList<ZipWrittenEntry> entries;
        long length;
        using (var w = new ZipStoreWriter(new FileStream(zip, FileMode.Create, FileAccess.ReadWrite)))
        {
            w.AddFile("a.jpg", a, 3_000_000, Now);
            w.AddFile("b.jpg", b, 1000, Now);
            w.Finish();
            entries = w.Entries;
            length = w.Position;
        }
        using (var fs = new FileStream(zip, FileMode.Open, FileAccess.ReadWrite))
        {
            fs.Position = entries[0].DataOffset + 2_500_000;
            int v = fs.ReadByte();
            fs.Position--;
            fs.WriteByte((byte)(v ^ 0xFF));
        }
        Assert.Equal(["a.jpg"], ZipVerifier.Verify(zip, entries, length));
        Assert.Single(ZipVerifier.Verify(zip, entries, length + 1));   // 大小不对
    }

    [Fact]
    public void ZipWriter_SourceChanged_IsRemovedAndArchiveStaysValid()
    {
        var a = WriteFile(@"src\a.jpg", 100);
        var b = WriteFile(@"src\b.jpg", 200);
        var zip = _dir.File("t.zip");
        using (var w = new ZipStoreWriter(new FileStream(zip, FileMode.Create, FileAccess.ReadWrite)))
        {
            w.AddFile("a.jpg", a, 100, Now);
            var ex = Assert.Throws<SourceChangedException>(() => w.AddFile("b.jpg", b, 999, Now));
            Assert.Equal("文件大小已改变", ex.Reason);
            Assert.Throws<SourceChangedException>(() => w.AddFile("c.jpg", _dir.File(@"src\missing.jpg"), 5, Now));
            w.AddFile("b.jpg", b, 200, Now);
            w.Finish();
        }
        using var z = ZipFile.OpenRead(zip);
        Assert.Equal(["a.jpg", "b.jpg"], z.Entries.Select(e => e.FullName));
        using var s = z.Entries[1].Open();
        Assert.Equal(200, s.CopyToCount());
    }

    [Fact]
    public void ZipWriter_ManyEntries_UsesZip64End()
    {
        var zip = _dir.File("many.zip");
        using (var w = new ZipStoreWriter(new FileStream(zip, FileMode.Create, FileAccess.ReadWrite)))
        {
            for (int i = 0; i < 70_000; i++) w.AddBytes($"f/{i}.txt", [(byte)i], Now);
            w.Finish();
        }
        using var z = ZipFile.OpenRead(zip);
        Assert.Equal(70_000, z.Entries.Count);
        Assert.Equal("f/69999.txt", z.Entries[^1].FullName);
    }

    // ---------------- 打包 ----------------

    private (List<BackupFile> Files, string Folder) Library(int count, int size)
    {
        var files = new List<BackupFile>();
        for (int i = 0; i < count; i++)
        {
            var p = WriteFile($@"lib\2019\IMG_{i:0000}.JPG", size, (byte)i);
            files.Add(FileOf(p, $"照片/lib/2019/IMG_{i:0000}.JPG", id: i + 1));
        }
        return (files, _dir.File("backup"));
    }

    [Fact]
    public void Run_SplitsIntoCompleteArchives_WithReadmeAndManifest()
    {
        var (files, folder) = Library(10, 100_000);
        var plan = BackupPlanner.Plan(null, files);
        var result = BackupRunner.Run(folder, null, plan, 350_000, Now);

        Assert.True(result.Archives.Count >= 3);
        Assert.Equal(10, result.FilesPacked);
        Assert.Empty(result.Skipped);
        var manifest = BackupManifest.Load(folder)!;
        Assert.Equal(10, manifest.Entries.Count);
        Assert.Equal(result.Archives, manifest.Archives.Select(a => a.Name));
        foreach (var name in result.Archives)
        {
            var path = Path.Combine(folder, name);
            Assert.True(new FileInfo(path).Length <= 350_000);
            using var z = ZipFile.OpenRead(path);
            Assert.Equal(BackupRunner.ReadmeEntry, z.Entries[0].FullName);
            Assert.Equal(BackupManifest.EntryName, z.Entries[^1].FullName);
            using var r = new StreamReader(z.Entries[^1].Open());
            var inner = BackupManifest.Parse(r.ReadToEnd());
            Assert.Contains(inner.Entries, e => e.Archive == name);   // 包里的清单包括它自己
        }
        // 每个文件在清单写的那个包里、CRC 对得上
        foreach (var e in manifest.Entries)
        {
            using var z = ZipFile.OpenRead(Path.Combine(folder, e.Archive));
            Assert.Equal(e.Crc, z.GetEntry(e.Entry)!.Crc32);
        }
        Assert.StartsWith("SmartPhoto-", result.Archives[0]);
    }

    [Fact]
    public void Run_BigFileGetsItsOwnArchive_OneFileMode()
    {
        var (files, folder) = Library(3, 50_000);
        var big = WriteFile(@"lib\big.mov", 500_000);
        files.Insert(1, FileOf(big, "照片/lib/big.mov"));
        var result = BackupRunner.Run(folder, null, BackupPlanner.Plan(null, files), 200_000, Now);
        var m = BackupManifest.Load(folder)!;
        string bigArchive = m.Entries.Single(e => e.Entry.EndsWith("big.mov")).Archive;
        Assert.Single(m.Entries, e => e.Archive == bigArchive);

        var one = BackupRunner.Run(_dir.File("one"), null, BackupPlanner.Plan(null, files), long.MaxValue, Now);
        Assert.Single(one.Archives);
    }

    [Fact]
    public void Run_SecondTime_PacksOnlyNew_AndKeepsNumbering()
    {
        var (files, folder) = Library(4, 10_000);
        BackupRunner.Run(folder, null, BackupPlanner.Plan(null, files), long.MaxValue, Now);

        var again = BackupRunner.Run(folder, BackupManifest.Load(folder), BackupPlanner.Plan(BackupManifest.Load(folder), files), long.MaxValue, Now);
        Assert.Empty(again.Archives);
        Assert.Equal(4, BackupManifest.Load(folder)!.Entries.Count);

        var p = WriteFile(@"lib\2019\IMG_new.JPG", 777);
        files.Add(FileOf(p, "照片/lib/2019/IMG_new.JPG"));
        var prev = BackupManifest.Load(folder);
        var third = BackupRunner.Run(folder, prev, BackupPlanner.Plan(prev, files), long.MaxValue, Now);
        Assert.Equal(["SmartPhoto-" + Now.ToLocalTime().ToString("yyyy-MM-dd") + "-2.zip"], third.Archives);
        Assert.Equal(1, third.FilesPacked);
        var m = BackupManifest.Load(folder)!;
        Assert.Equal(5, m.Entries.Count);
        Assert.Equal(2, m.Archives.Count);
    }

    [Fact]
    public void Run_RemovesArchiveLeftHalfWritten_ButKeepsCompleteOnes()
    {
        var (files, folder) = Library(2, 1000);
        BackupRunner.Run(folder, null, BackupPlanner.Plan(null, files), long.MaxValue, Now);
        string day = "SmartPhoto-" + Now.ToLocalTime().ToString("yyyy-MM-dd");
        // 程序在写第 2 个包时被关掉
        File.WriteAllBytes(Path.Combine(folder, day + "-2.zip.partial"), [0x50, 0x4b, 3, 4, 1, 2, 3]);
        // 用户自己拷进来的完整的包（清单里没有）：不动
        File.Copy(Path.Combine(folder, day + "-1.zip"), Path.Combine(folder, "SmartPhoto-2020-01-01-1.zip"));

        var prev = BackupManifest.Load(folder);
        Assert.Equal([day + "-2.zip.partial"], BackupRunner.RemoveUnfinished(folder));
        Assert.True(File.Exists(Path.Combine(folder, day + "-1.zip")));
        Assert.True(File.Exists(Path.Combine(folder, "SmartPhoto-2020-01-01-1.zip")));

        // 再备份：编号从 2 接着用
        files.Add(FileOf(WriteFile("lib/added.jpg", 500), "照片/lib/added.jpg"));
        var r = BackupRunner.Run(folder, prev, BackupPlanner.Plan(prev, files), long.MaxValue, Now);
        Assert.Equal([day + "-2.zip"], r.Archives);
    }

    [Fact]
    public void Plan_DatabaseWithSameFingerprint_IsNotPackedAgain()
    {
        BackupFile Db(string? fp, long size) => new(BackupFile.DatabaseSource, BackupFile.DatabaseEntry, size, 1, fp, BackupFileKind.Database);
        var prev = new BackupManifest
        {
            Entries = [new BackupEntry { Source = BackupFile.DatabaseSource, Entry = BackupFile.DatabaseEntry, Archive = "a.zip", Size = 100, Fp = "aa", Kind = BackupFileKind.Database }],
        };
        var same = BackupPlanner.Plan(prev, [Db("aa", 100)]);
        Assert.Empty(same.ToPack);
        Assert.Equal("a.zip", Assert.Single(same.Carried).Archive);

        Assert.Single(BackupPlanner.Plan(prev, [Db("bb", 100)]).ToPack);   // 改过
        Assert.Single(BackupPlanner.Plan(prev, [Db(null, 100)]).ToPack);   // 没有指纹：照旧每次打包
        var changed = BackupPlanner.Plan(prev, [Db("bb", 120)]);
        Assert.DoesNotContain(changed.Carried, e => e.Kind == BackupFileKind.Database);   // 旧的不留在清单里
    }

    [Fact]
    public void Run_SkipsFilesThatVanished()
    {
        var (files, folder) = Library(3, 1000);
        File.Delete(files[1].Source);
        var result = BackupRunner.Run(folder, null, BackupPlanner.Plan(null, files), long.MaxValue, Now);
        Assert.Equal(2, result.FilesPacked);
        Assert.Equal(files[1].Source, Assert.Single(result.Skipped).Path);
        Assert.Equal(2, BackupManifest.Load(folder)!.Entries.Count);
    }

    [Fact]
    public void Run_Cancelled_LeavesNoPartialArchive_AndManifestUnchanged()
    {
        var (files, folder) = Library(6, 100_000);
        using var cts = new CancellationTokenSource();
        var progress = new SyncProgress(p => { if (p.FilesDone >= 3) cts.Cancel(); });
        Assert.ThrowsAny<OperationCanceledException>(() =>
            BackupRunner.Run(folder, null, BackupPlanner.Plan(null, files), 250_000, Now, progress: progress, ct: cts.Token));
        var m = BackupManifest.Load(folder)!;
        var onDisk = Directory.GetFiles(folder, "*.zip").Select(Path.GetFileName).Order().ToList();
        Assert.Equal(m.Archives.Select(a => a.Name).Order(), onDisk!);   // 只有核对过、记进清单的包
        Assert.Empty(Directory.GetFiles(folder, "*.partial"));
        Assert.True(m.Entries.Count < 6);

        // 接着做：只打剩下的
        var rest = BackupRunner.Run(folder, m, BackupPlanner.Plan(m, files), 250_000, Now);
        Assert.Equal(6 - m.Entries.Count, rest.FilesPacked);
        Assert.Equal(6, BackupManifest.Load(folder)!.Entries.Count);
    }

    private sealed class SyncProgress(Action<BackupProgress> a) : IProgress<BackupProgress>
    {
        public void Report(BackupProgress value) => a(value);
    }

    [Fact]
    public void Run_PacksDatabaseSnapshotFromGivenFile()
    {
        var (files, folder) = Library(1, 100);
        var db = WriteFile("snap.db", 333);
        files.Add(new BackupFile(BackupFile.DatabaseSource, BackupFile.DatabaseEntry, 333, Now.Ticks, null, BackupFileKind.Database));
        var result = BackupRunner.Run(folder, null, BackupPlanner.Plan(null, files), long.MaxValue, Now, databaseFile: db);
        using var z = ZipFile.OpenRead(Path.Combine(folder, result.Archives[0]));
        Assert.Equal(BackupFile.DatabaseEntry, z.Entries[1].FullName);   // 读我.txt 后面第一个
        Assert.Equal(333, z.Entries[1].Length);
    }

    // ---------------- 清单 ----------------

    [Fact]
    public void Manifest_RoundTrips_AndRejectsNewerFormat()
    {
        var m = new BackupManifest
        {
            App = "1.0", CreatedUtc = Now, UpdatedUtc = Now,
            Archives = [new BackupArchiveInfo { Name = "a.zip", Size = 10, Files = 1, CreatedUtc = Now }],
            Entries = [new BackupEntry { Source = @"E:\照片\a.jpg", Entry = "照片/a.jpg", Archive = "a.zip", Size = 10, MTime = 5, Fp = "ab", Crc = 0xFFFFFFFF, Kind = BackupFileKind.Sidecar, PhotoId = 3, Deleted = true }],
        };
        var json = m.Serialize();
        Assert.Contains("\"kind\":\"Sidecar\"", json);
        var back = BackupManifest.Parse(json);
        var e = back.Entries.Single();
        Assert.Equal((@"E:\照片\a.jpg", 0xFFFFFFFFu, BackupFileKind.Sidecar, 3L, true), (e.Source, e.Crc, e.Kind, e.PhotoId!.Value, e.Deleted));
        Assert.Equal(BackupFileKind.Photo, BackupManifest.Parse("""{"format":1,"entries":[{"source":"x"}]}""").Entries[0].Kind);
        Assert.Throws<NotSupportedException>(() => BackupManifest.Parse("""{"format":2}"""));
        Assert.Throws<FormatException>(() => BackupManifest.Parse("{"));
    }

    // ---------------- 图库 ----------------

    [Fact]
    public void Library_CandidatesAndSnapshot()
    {
        var db = new LibraryDatabase(_dir.File("library.db"));
        long folder = db.AddFolder(_dir.File("lib")).Id;
        var meta = new PhotoMetadata { TakenAt = new DateTime(2019, 5, 1), TakenAtSource = TakenAtSource.ExifOriginal };
        db.UpsertPhotos([
            new PhotoFileRecord(folder, @"2019\a.jpg", 10, new DateTime(2020, 1, 1, 0, 0, 0, DateTimeKind.Utc), "jpg", meta, 1),
            new PhotoFileRecord(folder, @"2019\b.jpg", 20, new DateTime(2020, 1, 1, 0, 0, 0, DateTimeKind.Utc), "jpg", meta, 1),
        ]);
        var c = db.GetBackupCandidates();
        Assert.Equal(2, c.Count);
        Assert.Equal(Path.Combine(_dir.File("lib"), @"2019\a.jpg"), c[0].FullPath);
        Assert.Equal(2019, c[0].TakenAt.Year);
        Assert.False(c[0].Trashed);
        db.TrashPhotos([c[1].PhotoId], Now);
        Assert.True(db.GetBackupCandidates()[1].Trashed);

        long size = db.WriteBackupSnapshot(_dir.File("snap.db"));
        Assert.Equal(new FileInfo(_dir.File("snap.db")).Length, size);
        using var conn = new SqliteConnection($"Data Source={_dir.File("snap.db")};Pooling=False;Mode=ReadOnly");
        conn.Open();
        using var cmd = conn.CreateCommand();
        cmd.CommandText = "SELECT COUNT(*) FROM photos;";
        Assert.Equal(2L, cmd.ExecuteScalar());
        cmd.CommandText = "SELECT COUNT(*) FROM sqlite_master WHERE name IN ('ocr', 'ocr_fts', 'scene_embeddings', 'clip_frames');";
        Assert.Equal(0L, cmd.ExecuteScalar());
        cmd.CommandText = "SELECT COUNT(*) FROM sqlite_master WHERE name IN ('albums', 'persons', 'faces', 'edits');";
        Assert.Equal(4L, cmd.ExecuteScalar());
    }
}

internal static class StreamTestExtensions
{
    public static long CopyToCount(this Stream s)
    {
        long n = 0;
        var buf = new byte[8192];
        int r;
        while ((r = s.Read(buf)) > 0) n += r;
        return n;
    }
}
