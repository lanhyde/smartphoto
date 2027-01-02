using System.Buffers.Binary;
using System.Text;
using MetadataExtractor;
using MetadataExtractor.Formats.Exif;
using SmartPhoto.Core.Metadata;
using SmartPhoto.Tests.Support;

namespace SmartPhoto.Tests;

/// <summary>批量导出 / 分享前去除隐私信息（docs/design/export-share.md）：选项、文件名、去掉设备信息和位置时不留痕迹。</summary>
public sealed class ExportPrivacyTests
{
    private const string Make = "Apple";
    private const string Serial = "SN-0123456789";
    private const string MakerNote = "SECRET-MAKERNOTE-PAYLOAD-0123456789";

    /// <summary>
    /// 小端 TIFF：IFD0（Make、Model、Exif 指针、GPS 指针）→ Exif（DateTimeOriginal、ExposureTime、BodySerialNumber、MakerNote）
    /// → GPS（纬度经度）；IFD1 带一段"缩略图"。
    /// </summary>
    private static byte[] PhoneTiff()
    {
        var b = new byte[400];
        void U16(int o, int v) => BinaryPrimitives.WriteUInt16LittleEndian(b.AsSpan(o), (ushort)v);
        void U32(int o, uint v) => BinaryPrimitives.WriteUInt32LittleEndian(b.AsSpan(o), v);
        void Entry(int o, int tag, int type, uint count, uint value) { U16(o, tag); U16(o + 2, type); U32(o + 4, count); U32(o + 8, value); }
        void Ascii(int o, string s) => Encoding.ASCII.GetBytes(s).CopyTo(b, o);

        b[0] = b[1] = (byte)'I'; U16(2, 42); U32(4, 8);
        const int ifd0 = 8, make = 70, model = 80, exif = 100, date = 170, expo = 190, serial = 200, note = 216, gps = 260, gpsVals = 300, ifd1 = 350, thumb = 380;
        U16(ifd0, 4);
        Entry(ifd0 + 2, 0x010F, 2, (uint)Make.Length + 1, make);
        Entry(ifd0 + 14, 0x0110, 2, (uint)ExifBuilder.Model.Length + 1, model);
        Entry(ifd0 + 26, 0x8769, 4, 1, exif);
        Entry(ifd0 + 38, 0x8825, 4, 1, gps);
        U32(ifd0 + 50, ifd1);
        Ascii(make, Make); Ascii(model, ExifBuilder.Model);

        U16(exif, 4);
        Entry(exif + 2, 0x829A, 5, 1, expo);                                    // ExposureTime 1/120
        Entry(exif + 14, 0x9003, 2, (uint)ExifBuilder.DateTaken.Length + 1, date);
        Entry(exif + 26, 0x927C, 7, (uint)MakerNote.Length, note);
        Entry(exif + 38, 0xA431, 2, (uint)Serial.Length + 1, serial);
        U32(exif + 50, 0);
        U32(expo, 1); U32(expo + 4, 120);
        Ascii(date, ExifBuilder.DateTaken); Ascii(serial, Serial); Ascii(note, MakerNote);

        U16(gps, 2);
        Entry(gps + 2, 0x0002, 5, 3, gpsVals);
        Entry(gps + 14, 0x0004, 5, 3, gpsVals + 24);
        U32(gps + 26, 0);
        for (int i = 0; i < 6; i++) { U32(gpsVals + i * 8, (uint)(0x5A5A0000 + i)); U32(gpsVals + i * 8 + 4, 1); }   // 好认的经纬度字节

        U16(ifd1, 2);
        Entry(ifd1 + 2, 0x0201, 4, 1, thumb);
        Entry(ifd1 + 14, 0x0202, 4, 1, 16);
        U32(ifd1 + 26, 0);
        for (int i = 0; i < 16; i++) b[thumb + i] = 0xEE;
        return b;
    }

    private static bool Contains(byte[] haystack, byte[] needle) => haystack.AsSpan().IndexOf(needle) >= 0;
    private static bool Contains(byte[] haystack, string text) => Contains(haystack, Encoding.ASCII.GetBytes(text));
    private static readonly byte[] GpsMarker = [0x00, 0x00, 0x5A, 0x5A];

    private static IReadOnlyList<MetadataExtractor.Directory> Read(byte[] tiff) =>
        ImageMetadataReader.ReadMetadata(new MemoryStream(ExifBlock.InsertIntoJpeg([0xFF, 0xD8, 0xFF, 0xD9], tiff)));

    [Fact]
    public void Patch_WipesTheOldThumbnail()
    {
        var patched = ExifBlock.Patch(PhoneTiff(), 100, 80)!;
        Assert.False(Contains(patched, [0xEE, 0xEE, 0xEE, 0xEE]));
        Assert.Empty(Read(patched).OfType<ExifThumbnailDirectory>());
        Assert.Equal(Make, Read(patched).OfType<ExifIfd0Directory>().Single().GetString(ExifDirectoryBase.TagMake));
    }

    [Fact]
    public void RemoveLocation_LeavesNoGpsBytes()
    {
        var tiff = ExifBlock.Patch(PhoneTiff(), 100, 80)!;
        Assert.True(Contains(tiff, GpsMarker));
        var r = ExifBlock.ApplyOverrides(tiff, new ExifOverrides(RemoveLocation: true))!;
        Assert.False(Contains(r, GpsMarker));                         // 断开还不够：原来的坐标字节也没了
        Assert.Empty(Read(r).OfType<GpsDirectory>());
        Assert.Equal(ExifBuilder.DateTaken, Read(r).OfType<ExifSubIfdDirectory>().Single().GetString(ExifDirectoryBase.TagDateTimeOriginal));
    }

    [Fact]
    public void NewLocation_ReplacesOldGpsBytes()
    {
        var tiff = ExifBlock.Patch(PhoneTiff(), 100, 80)!;
        var r = ExifBlock.ApplyOverrides(tiff, new ExifOverrides(Location: (35.0, 139.0)))!;
        Assert.False(Contains(r, GpsMarker));
        Assert.True(Read(r).OfType<GpsDirectory>().Single().TryGetGeoLocation(out var g));
        Assert.Equal(35.0, g.Latitude, 4);
    }

    [Fact]
    public void RemoveDeviceInfo_DropsMakeModelSerialMakerNote_KeepsDateAndExposure()
    {
        var tiff = ExifBlock.Patch(PhoneTiff(), 100, 80)!;
        var r = ExifBlock.RemoveDeviceInfo(tiff)!;

        Assert.False(Contains(r, Make));
        Assert.False(Contains(r, ExifBuilder.Model));
        Assert.False(Contains(r, Serial));
        Assert.False(Contains(r, MakerNote));

        var dirs = Read(r);
        var ifd0 = dirs.OfType<ExifIfd0Directory>().Single();
        var sub = dirs.OfType<ExifSubIfdDirectory>().Single();
        Assert.False(ifd0.ContainsTag(ExifDirectoryBase.TagMake));
        Assert.False(ifd0.ContainsTag(ExifDirectoryBase.TagModel));
        Assert.False(sub.ContainsTag(ExifDirectoryBase.TagMakernote));
        Assert.False(sub.ContainsTag(ExifDirectoryBase.TagBodySerialNumber));
        Assert.Equal(ExifBuilder.DateTaken, sub.GetString(ExifDirectoryBase.TagDateTimeOriginal));
        Assert.True(sub.ContainsTag(ExifDirectoryBase.TagExposureTime));
        Assert.True(dirs.OfType<GpsDirectory>().Single().ContainsTag(GpsDirectory.TagLatitude));   // 位置是另一个选项
    }

    [Fact]
    public void RemoveMakerNote_KeepsEverythingElse()
    {
        var r = ExifBlock.RemoveMakerNote(ExifBlock.Patch(PhoneTiff(), 100, 80)!)!;
        Assert.False(Contains(r, MakerNote));
        Assert.True(Contains(r, Make));
        Assert.True(Contains(r, Serial));
        var dirs = Read(r);
        var sub = dirs.OfType<ExifSubIfdDirectory>().Single();
        Assert.False(sub.ContainsTag(ExifDirectoryBase.TagMakernote));
        Assert.Equal(ExifBuilder.DateTaken, sub.GetString(ExifDirectoryBase.TagDateTimeOriginal));
        Assert.True(dirs.OfType<GpsDirectory>().Single().ContainsTag(GpsDirectory.TagLatitude));
    }

    [Fact]
    public void RemoveDeviceInfo_WithNothingToRemove_StillValid()
    {
        var r = ExifBlock.RemoveDeviceInfo(ExifBlock.Empty())!;
        Assert.Empty(Read(r).OfType<ExifSubIfdDirectory>());
        Assert.Null(ExifBlock.RemoveDeviceInfo([1, 2, 3, 4, 5, 6, 7, 8]));
    }

    [Theory]
    [InlineData(null, 4032, 3024, 4032, 3024)]
    [InlineData(2048, 4032, 3024, 2048, 1536)]
    [InlineData(2048, 3024, 4032, 1536, 2048)]
    [InlineData(2048, 1200, 900, 1200, 900)]     // 比原图大：不放大
    [InlineData(1080, 4000, 1, 1080, 1)]
    public void TargetSize_OnlyShrinks(int? max, int w, int h, int ew, int eh) =>
        Assert.Equal((ew, eh), new ExportOptions(MaxLongSide: max).TargetSize(w, h));

    [Fact]
    public void Combine_RemoveLocationOverridesUserLocation()
    {
        var user = new ExifOverrides(new DateTime(2001, 1, 1), (1.0, 2.0));
        Assert.Same(user, ExportOptions.Default.Combine(user));
        var c = new ExportOptions(RemoveLocation: true).Combine(user)!;
        Assert.Equal(new DateTime(2001, 1, 1), c.TakenAt);
        Assert.Null(c.Location);
        Assert.True(c.RemoveLocation);
        Assert.True(new ExportOptions(RemoveLocation: true).Combine(null)!.RemoveLocation);
    }

    [Fact]
    public void Options_RoundTripThroughSettings()
    {
        var o = new ExportOptions(2048, ExportOptions.StandardQuality, true, true);
        Assert.Equal(o, ExportOptions.Parse(o.Serialize(), ExportOptions.Default));
        Assert.Equal(ExportOptions.Default, ExportOptions.Parse(ExportOptions.Default.Serialize(), ExportOptions.ShareDefault));
        Assert.Same(ExportOptions.ShareDefault, ExportOptions.Parse("garbage", ExportOptions.ShareDefault));
        Assert.Same(ExportOptions.ShareDefault, ExportOptions.Parse(null, ExportOptions.ShareDefault));
    }

    [Fact]
    public void Naming_SuggestsJpg_AndAvoidsTheOriginal()
    {
        Assert.Equal("IMG_1.jpg", ExportNaming.SuggestFileName(@"C:\p\IMG_1.HEIC", @"C:\p"));
        Assert.Equal("IMG_1_导出.jpg", ExportNaming.SuggestFileName(@"C:\p\IMG_1.JPG", @"C:\p"));   // 和原图同名
        Assert.Equal("IMG_1.jpg", ExportNaming.SuggestFileName(@"C:\p\IMG_1.JPG", @"D:\out"));
    }

    [Fact]
    public void Naming_BatchNeverCollides()
    {
        var taken = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var existing = new HashSet<string>(StringComparer.OrdinalIgnoreCase) { @"D:\out\B.jpg" };
        bool Exists(string p) => existing.Contains(p);

        Assert.Equal(@"D:\out\A.jpg", ExportNaming.UniquePath(@"C:\p\A.HEIC", @"D:\out", taken, Exists));
        Assert.Equal(@"D:\out\A (2).jpg", ExportNaming.UniquePath(@"C:\p\A.JPG", @"D:\out", taken, Exists));   // 同名的 HEIC 和 JPG
        Assert.Equal(@"D:\out\B (2).jpg", ExportNaming.UniquePath(@"C:\p\B.png", @"D:\out", taken, Exists));   // 已经有这个文件
        Assert.Equal(@"C:\p\C_导出.jpg", ExportNaming.UniquePath(@"C:\p\C.jpg", @"C:\p", taken, Exists));      // 导出到原图的文件夹
    }
}
