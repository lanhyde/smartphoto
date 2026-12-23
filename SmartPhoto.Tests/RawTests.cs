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
/// RAW 支持（docs/design/raw.md）。照片库：
///   IMG_0001.CR3 + IMG_0001.JPG   RAW+JPEG：只显示 JPEG，带 RAW 标记
///   IMG_0002.NEF                  单独的 RAW
///   IMG_0003.JPG                  普通照片
///   sub\IMG_0001.ARW              别的文件夹里同名：不和上面的 JPEG 配
/// </summary>
public sealed class RawTests : IDisposable
{
    private readonly TempDir _dir = new();
    private readonly string _lib;
    private readonly LibraryDatabase _db;
    private readonly LibraryScanner _scanner;

    public RawTests()
    {
        _lib = _dir.File("lib");
        _dir.Write(@"lib\IMG_0001.CR3", JunkJpeg);
        _dir.Write(@"lib\IMG_0001.JPG", JunkJpeg);
        _dir.Write(@"lib\IMG_0002.NEF", JunkJpeg);
        _dir.Write(@"lib\IMG_0003.JPG", JunkJpeg);
        _dir.Write(@"lib\sub\IMG_0001.ARW", JunkJpeg);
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

    private static string Shown(TimelineIndex t) =>
        string.Join(",", t.Photos.Select(p => p.RelativePath + (p.HasRaw ? "[RAW]" : "")).OrderBy(x => x, StringComparer.Ordinal));

    [Theory]
    [InlineData("IMG_1.CR3", "cr3")]
    [InlineData("a.nef", "nef")]
    [InlineData("b.Arw", "arw")]
    [InlineData("c.RAF", "raf")]
    [InlineData("d.rw2", "rw2")]
    [InlineData("e.ORF", "orf")]
    [InlineData("f.dng", "dng")]
    public void Formats_RawExtensions(string name, string format)
    {
        Assert.True(SupportedFormats.TryGetFormat(name, out var f));
        Assert.Equal(format, f);
        Assert.True(SupportedFormats.IsRaw(f));
        Assert.False(SupportedFormats.IsVideo(f));
        Assert.Equal(format != "dng", SupportedFormats.NeedsRawExtension(f));
    }

    [Theory]
    [InlineData("jpg")]
    [InlineData("heic")]
    [InlineData("tiff")]
    [InlineData("mov")]
    [InlineData(null)]
    public void Formats_OthersAreNotRaw(string? format) => Assert.False(SupportedFormats.IsRaw(format));

    [Fact]
    public async Task RawPlusJpeg_ShowsOnlyJpeg_StandaloneRawShows()
    {
        await _scanner.ScanAsync();
        Assert.Equal(@"IMG_0001.JPG[RAW],IMG_0002.NEF[RAW],IMG_0003.JPG,sub\IMG_0001.ARW[RAW]", Shown(TimelineIndex.Load(_db)));
        Assert.Equal(Path.Combine(_lib, "IMG_0001.CR3"), _db.FindRawCompanion(IdOf("IMG_0001.JPG")));
        Assert.Null(_db.FindRawCompanion(IdOf("IMG_0003.JPG")));
        Assert.Null(_db.FindRawCompanion(IdOf("IMG_0002.NEF")));
        Assert.Equal(4, _db.CountPhotos());
    }

    [Fact]
    public async Task JpegGone_RawShowsAgain()
    {
        await _scanner.ScanAsync();
        File.Delete(Path.Combine(_lib, "IMG_0001.JPG"));
        await _scanner.ScanAsync();
        Assert.Equal(@"IMG_0001.CR3[RAW],IMG_0002.NEF[RAW],IMG_0003.JPG,sub\IMG_0001.ARW[RAW]", Shown(TimelineIndex.Load(_db)));
    }

    [Fact]
    public async Task JpegAddedLater_HidesRaw()
    {
        await _scanner.ScanAsync();
        _dir.Write(@"lib\IMG_0002.jpg", JunkJpeg);
        await _scanner.ScanAsync();
        Assert.Equal(@"IMG_0001.JPG[RAW],IMG_0002.jpg[RAW],IMG_0003.JPG,sub\IMG_0001.ARW[RAW]", Shown(TimelineIndex.Load(_db)));
    }

    [Fact]
    public async Task Trash_RawStaysHidden_PurgeTakesRawAlong()
    {
        await _scanner.ScanAsync();
        long jpg = IdOf("IMG_0001.JPG");
        _db.TrashPhotos([jpg], DateTime.UtcNow);
        Assert.Equal(@"IMG_0002.NEF[RAW],IMG_0003.JPG,sub\IMG_0001.ARW[RAW]", Shown(TimelineIndex.Load(_db)));
        Assert.Equal("IMG_0001.JPG[RAW]", Shown(TimelineIndex.Load(_db, trash: true)));

        var purge = Assert.Single(_db.GetTrashToPurge(DateTime.MaxValue, [jpg]));
        Assert.Equal(Path.Combine(_lib, "IMG_0001.CR3"), purge.RawPath);
        Assert.Null(purge.LiveVideoPath);
    }

    [Fact]
    public async Task Search_Raw()
    {
        await _scanner.ScanAsync();
        var raw = PhotoSearch.Parse("RAW")!;
        Assert.Equal(3, TimelineIndex.Load(_db).Photos.Count(raw));
    }

    // ---------------- 元数据 ----------------

    /// <summary>
    /// 像 NEF / ARW 的小 TIFF：IFD0 是 160×120 的缩略图（NewSubfileType = 1），SubIFDs 里是 6000×4000 的全尺寸，
    /// 拍摄时间只在 Exif IFD 里。
    /// </summary>
    private static byte[] NefLikeTiff()
    {
        var ms = new MemoryStream();
        var w = new BinaryWriter(ms);
        void Entry(ushort tag, ushort type, uint count, uint value) { w.Write(tag); w.Write(type); w.Write(count); w.Write(value); }
        w.Write("II"u8); w.Write((ushort)42); w.Write(8u);
        // IFD0 @8：7 项 → 2 + 84 + 4 = 90 → 98
        w.Write((ushort)7);
        Entry(0x00FE, 4, 1, 1);          // NewSubfileType = 缩略图
        Entry(0x0100, 4, 1, 160);
        Entry(0x0101, 4, 1, 120);
        Entry(0x0112, 3, 1, 6);          // Orientation = 转 90°
        Entry(0x0132, 2, 20, 98);        // DateTime（修改时间）
        Entry(0x014A, 4, 1, 118);        // SubIFDs
        Entry(0x8769, 4, 1, 160);        // Exif IFD
        w.Write(0u);
        w.Write("2020:01:02 03:04:05\0"u8);   // @98
        // 全尺寸 SubIFD @118：3 项 → 42 → 160
        w.Write((ushort)3);
        Entry(0x00FE, 4, 1, 0);
        Entry(0x0100, 4, 1, 6000);
        Entry(0x0101, 4, 1, 4000);
        w.Write(0u);
        // Exif IFD @160：1 项 → 18 → 178
        w.Write((ushort)1);
        Entry(0x9003, 2, 20, 178);       // DateTimeOriginal
        w.Write(0u);
        w.Write("2019:11:29 17:13:55\0"u8);   // @178
        return ms.ToArray();
    }

    [Fact]
    public void Metadata_RawUsesFullResolutionSize_AndOriginalDate()
    {
        var m = PhotoMetadataReader.Read(new MemoryStream(NefLikeTiff()), raw: true, DateTime.UtcNow);
        Assert.Equal((6000, 4000), (m.Width, m.Height));
        Assert.Equal(new DateTime(2019, 11, 29, 17, 13, 55), m.TakenAt);
        Assert.Equal(TakenAtSource.ExifOriginal, m.TakenAtSource);
        Assert.Equal(6, m.Orientation);
    }

    [Fact]
    public void Export_FillsDateAndLocationFromRaw_UserValuesWin()
    {
        var raw = new PhotoMetadata
        {
            TakenAt = new DateTime(2019, 11, 29, 17, 13, 55), TakenAtSource = TakenAtSource.ExifOriginal,
            Latitude = 35.0, Longitude = 139.0,
        };
        Assert.Equal(new ExifOverrides(raw.TakenAt, (35.0, 139.0)), ExifOverrides.FillFromRaw(null, raw));

        var userDate = new DateTime(2020, 1, 1, 9, 0, 0);
        Assert.Equal(new ExifOverrides(userDate, (35.0, 139.0)), ExifOverrides.FillFromRaw(new ExifOverrides(TakenAt: userDate), raw));
        Assert.Equal(new ExifOverrides(raw.TakenAt, null, RemoveLocation: true),
            ExifOverrides.FillFromRaw(new ExifOverrides(RemoveLocation: true), raw));

        // RAW 里没有拍摄时间、没有位置：什么都不写
        Assert.Null(ExifOverrides.FillFromRaw(null, PhotoMetadataReader.Fallback(DateTime.UtcNow)));
    }

    [Fact]
    public void Metadata_NonRawTiffKeepsIfd0Size()
    {
        var m = PhotoMetadataReader.Read(new MemoryStream(NefLikeTiff()), raw: false, DateTime.UtcNow);
        Assert.Equal((160, 120), (m.Width, m.Height));
        Assert.Equal(TakenAtSource.ExifOriginal, m.TakenAtSource);
    }
}
