using MetadataExtractor;
using MetadataExtractor.Formats.Exif;
using SmartPhoto.Core.Metadata;
using SmartPhoto.Tests.Support;

namespace SmartPhoto.Tests;

/// <summary>导出时搬运 EXIF：从 JPEG / HEIC 原图读出整块，修正几个字段，插进新 JPEG。</summary>
public sealed class ExifBlockTests : IDisposable
{
    private readonly TempDir _dir = new();
    public void Dispose() => _dir.Dispose();

    [Fact]
    public void ReadsFromJpeg_SkippingOtherSegments()
    {
        var tiff = ExifBuilder.Tiff();
        Assert.Equal(tiff, ExifBlock.ReadTiff(_dir.Write("a.jpg", ExifBuilder.Jpeg(tiff))));
    }

    [Theory]
    [InlineData(0)]
    [InlineData(1)]
    public void ReadsFromHeic_ExifItemViaIloc(int ilocVersion)
    {
        var tiff = ExifBuilder.Tiff();
        Assert.Equal(tiff, ExifBlock.ReadTiff(_dir.Write("a.heic", ExifBuilder.Heic(tiff, ilocVersion))));
    }

    [Fact]
    public void FilesWithoutExif_ReturnNull()
    {
        Assert.Null(ExifBlock.ReadTiff(_dir.Write("plain.jpg", [0xFF, 0xD8, 0xFF, 0xD9])));
        Assert.Null(ExifBlock.ReadTiff(_dir.Write("x.png", [0x89, (byte)'P', (byte)'N', (byte)'G', 0, 0, 0, 0])));
        Assert.Null(ExifBlock.ReadTiff(_dir.File("missing.jpg")));
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void Patch_FixesOrientationSizeColorSpace_DropsThumbnail_KeepsTheRest(bool littleEndian)
    {
        var tiff = ExifBuilder.Tiff(littleEndian);
        var patched = ExifBlock.Patch(tiff, 1234, 567);
        Assert.NotNull(patched);
        Assert.Equal(tiff.Length, patched.Length);
        Assert.Equal(6, tiff[littleEndian ? 30 : 31]);   // 原数组不被修改（Orientation 值的低字节仍是 6）

        // 包成 JPEG，用 MetadataExtractor 读回来验证
        var jpeg = ExifBlock.InsertIntoJpeg([0xFF, 0xD8, 0xFF, 0xD9], patched);
        var dirs = ImageMetadataReader.ReadMetadata(new MemoryStream(jpeg));
        var ifd0 = dirs.OfType<ExifIfd0Directory>().Single();
        var sub = dirs.OfType<ExifSubIfdDirectory>().Single();

        Assert.Equal(1, ifd0.GetInt32(ExifDirectoryBase.TagOrientation));
        Assert.Equal(ExifBuilder.Model, ifd0.GetString(ExifDirectoryBase.TagModel));
        Assert.Equal(ExifBuilder.DateTaken, sub.GetString(ExifDirectoryBase.TagDateTimeOriginal));
        Assert.Equal(1, sub.GetInt32(ExifDirectoryBase.TagColorSpace));            // sRGB
        Assert.Equal(1234, sub.GetInt32(ExifDirectoryBase.TagExifImageWidth));     // LONG
        Assert.Equal(567, sub.GetInt32(ExifDirectoryBase.TagExifImageHeight));     // SHORT
        Assert.Empty(dirs.OfType<ExifThumbnailDirectory>());                       // IFD1 去掉了
    }

    [Fact]
    public void Patch_RejectsNonTiff() => Assert.Null(ExifBlock.Patch([1, 2, 3, 4, 5, 6, 7, 8], 10, 10));

    [Fact]
    public void InsertIntoJpeg_PutsApp1RightAfterSoi()
    {
        var tiff = ExifBuilder.Tiff();
        var jpeg = ExifBlock.InsertIntoJpeg([0xFF, 0xD8, 0xFF, 0xDB, 0x00, 0x02, 0xFF, 0xD9], tiff);
        Assert.Equal([0xFF, 0xD8, 0xFF, 0xE1], jpeg[..4]);
        Assert.Equal(tiff, ExifBlock.FromJpeg(jpeg));
        Assert.Equal([0xFF, 0xDB, 0x00, 0x02, 0xFF, 0xD9], jpeg[^6..]);   // 原来的段原样跟在后面
    }

    /// <summary>安卓手机：IFD1 里一张大预览图，EXIF 接近 64 KB。断开的 IFD1 切掉后，改过的时间和位置还能写进去。</summary>
    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void TrimUnreferencedTail_DropsDetachedThumbnail_SoOverridesStillFit(bool littleEndian)
    {
        var small = ExifBuilder.Tiff(littleEndian);
        var big = new byte[65_396];                       // 和实测的那张照片一样大：IFD1 后面是大预览图
        small.CopyTo(big, 0);
        var patched = ExifBlock.Patch(big, 2296, 4080)!;

        var trimmed = ExifBlock.TrimUnreferencedTail(patched);
        Assert.Equal(134, trimmed.Length);                // IFD0、Model、Exif IFD、拍摄时间到 134 为止；IFD1 在 134
        Assert.Equal(patched[..134], trimmed);

        var withDate = ExifBlock.ApplyOverrides(trimmed, new Core.Metadata.ExifOverrides(new DateTime(2026, 11, 7, 19, 33, 33), (35.79, 139.98)))!;
        byte[] jpeg = [0xFF, 0xD8, 0xFF, 0xD9];
        var dirs = ImageMetadataReader.ReadMetadata(new MemoryStream(ExifBlock.InsertIntoJpeg(jpeg, withDate)));
        Assert.Equal("2026:11:07 19:33:33", dirs.OfType<ExifSubIfdDirectory>().Single().GetString(ExifDirectoryBase.TagDateTimeOriginal));
        Assert.Equal(ExifBuilder.Model, dirs.OfType<ExifIfd0Directory>().Single().GetString(ExifDirectoryBase.TagModel));
        Assert.True(dirs.OfType<GpsDirectory>().Single().TryGetGeoLocation(out _));

        // 不切的话放不下：整块 EXIF 会被丢掉（这就是要修的问题）
        var untrimmed = ExifBlock.ApplyOverrides(patched, new Core.Metadata.ExifOverrides(new DateTime(2026, 11, 7, 19, 33, 33)))!;
        Assert.Same(jpeg, ExifBlock.InsertIntoJpeg(jpeg, untrimmed));
    }

    [Fact]
    public void TrimUnreferencedTail_LeavesUnknownStructuresAlone()
    {
        var tiff = ExifBuilder.Tiff();
        tiff[8 + 14] = 0x4A; tiff[8 + 15] = 0x01;   // IFD0 第 2 个条目（Orientation）的 tag 改成 SubIFDs（0x014A），小端
        Assert.Same(tiff, ExifBlock.TrimUnreferencedTail(tiff));
        byte[] notTiff = [1, 2, 3, 4, 5, 6, 7, 8];
        Assert.Same(notTiff, ExifBlock.TrimUnreferencedTail(notTiff));
    }

    [Fact]
    public void InsertIntoJpeg_SkipsExifLargerThanOneSegment()
    {
        byte[] jpeg = [0xFF, 0xD8, 0xFF, 0xD9];
        Assert.Same(jpeg, ExifBlock.InsertIntoJpeg(jpeg, new byte[70_000]));
    }
}
