using SmartPhoto.Core;
using SmartPhoto.Core.Import;
using SmartPhoto.Core.Storage;
using SmartPhoto.Core.Timeline;
using SmartPhoto.Tests.Support;

namespace SmartPhoto.Tests;

/// <summary>从手机导入：配对、去重、文件布局、导入记录（式样书 docs/design/phone-import.md）。</summary>
public sealed class ImportTests
{
    private static DeviceItem D(string folder, string name, long size, DateTime? taken, DateTime? modified = null) =>
        new(DeviceItem.MakeKey(folder, name, size), folder, name, size, taken, modified ?? taken ?? new DateTime(2025, 1, 1));

    private static readonly DateTime T1 = new(2025, 12, 7, 0, 36, 48);
    private static readonly DateTime T2 = new(2025, 12, 26, 17, 39, 32);

    // ---------------- 配对 ----------------

    [Fact]
    public void Catalog_PairsLivePhotos_SkipsSidecars_SortsNewestFirst()
    {
        var groups = ImportCatalog.Build([
            D("202512_a", "IMG_7165.HEIC", 3_177_209, T1),
            D("202512_a", "IMG_7165.MOV", 4_981_368, null, T1),
            D("202512_a", "IMG_7186.heic", 2_852_880, T2),
            D("202512_a", "img_7186.mov", 4_711_286, null, T2),   // 大小写不同也配
            D("202512_a", "IMG_7190.MOV", 40_000_000, null, T2.AddHours(1)),   // 没有同名照片：普通视频
            D("202512_a", "IMG_2006.AAE", 0, null, T1),                          // 编辑记录：跳过
            D("202511_a", "IMG_7165.MOV", 5, null, T1.AddDays(-30)),            // 别的文件夹的同名 MOV：不配
            D("202512_a", "IMG_7168.PNG", 705_943, T1.AddMinutes(5)),          // 截屏：普通照片
        ]);

        Assert.Equal(["IMG_7190.MOV", "IMG_7186.heic", "IMG_7168.PNG", "IMG_7165.HEIC", "IMG_7165.MOV"], groups.Select(g => g.Main.Name));
        var live = groups.Single(g => g.Main.Name == "IMG_7165.HEIC");
        Assert.True(live.IsLive);
        Assert.Equal("IMG_7165.MOV", live.LiveVideo!.Name);
        Assert.Equal("202512_a", live.LiveVideo.Folder);
        Assert.Equal(3_177_209 + 4_981_368, live.TotalSize);
        Assert.Equal("img_7186.mov", groups.Single(g => g.Main.Name == "IMG_7186.heic").LiveVideo!.Name);
        Assert.True(groups.Single(g => g.Main.Name == "IMG_7190.MOV").IsVideo);
        Assert.False(groups.Single(g => g.Main.Name == "IMG_7168.PNG").IsLive);
        Assert.True(groups.Single(g => g.Main.Folder == "202511_a").IsVideo);
    }

    // ---------------- 去重 ----------------

    [Fact]
    public void Dedupe_ThreeRules()
    {
        var a = D("202512_a", "IMG_1.HEIC", 100, T1);
        var b = D("202512_a", "IMG_2.HEIC", 200, T2);
        var c = D("202512_a", "IMG_3.HEIC", 300, T2);
        var d = D("202512_a", "IMG_4.HEIC", 400, T2);
        var history = new List<ImportRecord>
        {
            Rec("iphone-A", a),                                  // 规则 1：同一台设备同一个 key
            Rec("iphone-OLD", b with { Key = "other/key" }),     // 规则 2：别的设备，同名同大小同时间
            Rec("iphone-OLD", c with { Size = 301 }),            // 大小不同：不算
        };
        var library = new[] { ("IMG_4.HEIC", 400L) };            // 规则 3：图库里有

        var dedupe = new ImportDedupe("iphone-A", history, library);
        Assert.Equal(ImportStatus.ImportedFromThisDevice, dedupe.Classify(a));
        Assert.Equal(ImportStatus.ImportedElsewhere, dedupe.Classify(b));
        Assert.Equal(ImportStatus.New, dedupe.Classify(c));
        Assert.Equal(ImportStatus.InLibrary, dedupe.Classify(d));

        // 规则 2 精确到秒：差一秒就不是同一张
        Assert.Equal(ImportStatus.New, dedupe.Classify(b with { Key = "x", TakenAt = T2.AddSeconds(1) }));
        Assert.Equal(ImportStatus.ImportedElsewhere, dedupe.Classify(b with { Key = "x", TakenAt = T2.AddMilliseconds(400) }));

        // 另一台设备看规则 1 的记录：同名同大小同时间 → 规则 2 命中
        var other = new ImportDedupe("iphone-B", history, []);
        Assert.Equal(ImportStatus.ImportedElsewhere, other.Classify(a));

        static ImportRecord Rec(string dev, DeviceItem i) =>
            new(dev, dev, i.Key, i.Name, i.Size, i.Date, @"D:\Photos\" + i.Name, DateTime.UtcNow);
    }

    [Fact]
    public void Dedupe_LibraryFiles_UsesFileNameAndSize()
    {
        var lib = TimelineIndex.FromPhotos(
            [new LibraryFolder(1, @"D:\Photos", DateTime.UtcNow, null)],
            [new TimelinePhoto(1, 0, @"2025\12\IMG_9.HEIC", 900, 0, 0, 0, 0, 1)]);
        Assert.Equal([("IMG_9.HEIC", 900L)], ImportDedupe.LibraryFiles(lib));
        var dedupe = new ImportDedupe("x", [], ImportDedupe.LibraryFiles(lib));
        Assert.Equal(ImportStatus.InLibrary, dedupe.Classify(D("f", "img_9.heic", 900, T1)));
    }

    // ---------------- 文件布局 ----------------

    [Fact]
    public void Planner_YearMonthFolder()
    {
        var p = Assert.IsType<ImportPlacement.Place>(ImportPlanner.Place(@"D:\Photos", T1, "IMG_7165.HEIC", 10, "IMG_7165.MOV", _ => null));
        Assert.Equal(@"D:\Photos\2025\12\IMG_7165.HEIC", p.MainPath);
        Assert.Equal(@"D:\Photos\2025\12\IMG_7165.MOV", p.LiveVideoPath);
    }

    [Fact]
    public void Planner_SameFileIsAlreadyThere_DifferentFileGetsSuffix_LiveKeepsPair()
    {
        var existing = new Dictionary<string, long>(StringComparer.OrdinalIgnoreCase)
        {
            [@"D:\P\2025\12\IMG_1.HEIC"] = 999,       // 同名不同大小
            [@"D:\P\2025\12\IMG_1 (1).MOV"] = 5,      // 后缀 (1) 的视频被占了：实况两个文件要同一个后缀
            [@"D:\P\2025\12\IMG_2.HEIC"] = 100,       // 同名同大小
        };
        long? SizeOf(string p) => existing.TryGetValue(p, out var s) ? s : null;

        var p1 = Assert.IsType<ImportPlacement.Place>(ImportPlanner.Place(@"D:\P", T1, "IMG_1.HEIC", 100, "IMG_1.MOV", SizeOf));
        Assert.Equal(@"D:\P\2025\12\IMG_1 (2).HEIC", p1.MainPath);
        Assert.Equal(@"D:\P\2025\12\IMG_1 (2).MOV", p1.LiveVideoPath);

        var p2 = Assert.IsType<ImportPlacement.AlreadyThere>(ImportPlanner.Place(@"D:\P", T1, "IMG_2.HEIC", 100, null, SizeOf));
        Assert.Equal(@"D:\P\2025\12\IMG_2.HEIC", p2.ExistingPath);

        // 不是实况：(1) 的视频被占不影响照片
        var p3 = Assert.IsType<ImportPlacement.Place>(ImportPlanner.Place(@"D:\P", T1, "IMG_1.HEIC", 100, null, SizeOf));
        Assert.Equal(@"D:\P\2025\12\IMG_1 (1).HEIC", p3.MainPath);
        Assert.Null(p3.LiveVideoPath);
    }

    [Fact]
    public void Planner_RealFileSystem()
    {
        using var dir = new TempDir();
        dir.Write(@"2025\12\IMG_1.HEIC", new byte[3]);
        Assert.IsType<ImportPlacement.AlreadyThere>(ImportPlanner.Place(dir.Path, T1, "IMG_1.HEIC", 3, null));
        var p = Assert.IsType<ImportPlacement.Place>(ImportPlanner.Place(dir.Path, T1, "IMG_1.HEIC", 4, null));
        Assert.EndsWith("IMG_1 (1).HEIC", p.MainPath);
        Assert.Equal(Path.Combine(dir.Path, ".smartphoto-import", "s1"), ImportPlanner.StagingFolder(dir.Path, "s1"));
    }

    [Fact]
    public void Planner_SameNameSameSize_DifferentContent_GetsSuffix()
    {
        // 换了手机：IMG_0001 重新编号，大小又碰巧一样
        using var dir = new TempDir();
        dir.Write(@"2025\12\IMG_1.HEIC", [1, 2, 3]);
        dir.Write(@"staging\same.HEIC", [1, 2, 3]);
        dir.Write(@"staging\other.HEIC", [1, 2, 4]);
        Assert.IsType<ImportPlacement.AlreadyThere>(
            ImportPlanner.Place(dir.Path, T1, "IMG_1.HEIC", 3, null, Path.Combine(dir.Path, @"staging\same.HEIC")));
        var p = Assert.IsType<ImportPlacement.Place>(
            ImportPlanner.Place(dir.Path, T1, "IMG_1.HEIC", 3, null, Path.Combine(dir.Path, @"staging\other.HEIC")));
        Assert.EndsWith("IMG_1 (1).HEIC", p.MainPath);
    }

    [Fact]
    public void SameBytes_ComparesAcrossBufferBoundary()
    {
        using var dir = new TempDir();
        var a = new byte[(1 << 16) + 10];
        var b = (byte[])a.Clone();
        b[^1] = 1;
        dir.Write("a", a);
        dir.Write("a2", a);
        dir.Write("b", b);
        Assert.True(ImportPlanner.SameBytes(Path.Combine(dir.Path, "a"), Path.Combine(dir.Path, "a2")));
        Assert.False(ImportPlanner.SameBytes(Path.Combine(dir.Path, "a"), Path.Combine(dir.Path, "b")));
    }

    [Fact]
    public void Planner_Space()
    {
        const long GB = 1L << 30;
        Assert.True(ImportPlanner.HasEnoughSpace(2 * GB, 3 * GB));
        Assert.False(ImportPlanner.HasEnoughSpace(2 * GB + 1, 3 * GB));   // 要留 1 GB
        Assert.False(ImportPlanner.HasEnoughSpace(1, GB / 2));
    }

    // ---------------- 导入记录 ----------------

    [Fact]
    public void History_RoundTrip_UpsertsByDeviceAndKey_AndClears()
    {
        using var dir = new TempDir();
        var db = new LibraryDatabase(dir.File("library.db"));
        var now = new DateTime(2026, 11, 28, 3, 0, 0, DateTimeKind.Utc);
        var a = new ImportRecord("dev", "Lan 的 iPhone", "k1", "IMG_1.HEIC", 100, T1, @"D:\P\2025\12\IMG_1.HEIC", now);
        var b = new ImportRecord("dev", "Lan 的 iPhone", "k2", "IMG_2.MOV", 200, null, @"D:\P\2025\12\IMG_2.MOV", now);
        db.AddImportRecords([a, b]);
        db.AddImportRecords([a with { DestPath = @"E:\New\IMG_1.HEIC" }]);   // 同一个 key 再导入：覆盖

        var all = db.GetImportHistory().OrderBy(r => r.ItemKey).ToList();
        Assert.Equal(2, db.CountImportHistory());
        Assert.Equal(@"E:\New\IMG_1.HEIC", all[0].DestPath);
        Assert.Equal(T1, all[0].DeviceDate);
        Assert.Equal(now, all[0].ImportedAtUtc);
        Assert.Null(all[1].DeviceDate);

        // 读回来的记录直接给去重用
        var dedupe = new ImportDedupe("dev", all, []);
        Assert.Equal(ImportStatus.ImportedFromThisDevice, dedupe.Classify(new DeviceItem("k1", "f", "IMG_1.HEIC", 100, T1, T1)));

        db.ClearImportHistory();
        Assert.Equal(0, db.CountImportHistory());
    }
}
