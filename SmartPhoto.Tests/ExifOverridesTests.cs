using MetadataExtractor;
using MetadataExtractor.Formats.Exif;
using SmartPhoto.Core;
using SmartPhoto.Core.Metadata;
using SmartPhoto.Tests.Support;

namespace SmartPhoto.Tests;

/// <summary>导出时写进改过的拍摄时间和位置（docs/design/date-location.md 3.6）。</summary>
public sealed class ExifOverridesTests
{
    private static readonly DateTime NewTime = new(1998, 8, 1, 12, 34, 56);

    private static IReadOnlyList<MetadataExtractor.Directory> Read(byte[] tiff) =>
        ImageMetadataReader.ReadMetadata(new MemoryStream(ExifBlock.InsertIntoJpeg([0xFF, 0xD8, 0xFF, 0xD9], tiff)));

    private static GeoLocation? Gps(byte[] tiff) =>
        Read(tiff).OfType<GpsDirectory>().SingleOrDefault() is { } g && g.TryGetGeoLocation(out var loc) ? loc : null;

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void WritesDateAndGps_KeepsEverythingElse(bool littleEndian)
    {
        var tiff = ExifBlock.Patch(ExifBuilder.Tiff(littleEndian), 100, 80)!;
        var r = ExifBlock.ApplyOverrides(tiff, new ExifOverrides(NewTime, (-33.856812, 151.215307)));
        Assert.NotNull(r);
        // 原来的拍摄时间被换掉了：旧的字节清零，不留在文件里；其它原来的数据不动，新东西都在后面
        Assert.Equal(-1, System.Text.Encoding.ASCII.GetString(r).IndexOf(ExifBuilder.DateTaken, StringComparison.Ordinal));
        Assert.Contains(ExifBuilder.Model, System.Text.Encoding.ASCII.GetString(r[..tiff.Length]));
        var dirs = Read(r);
        var ifd0 = dirs.OfType<ExifIfd0Directory>().Single();
        var sub = dirs.OfType<ExifSubIfdDirectory>().Single();
        Assert.Equal("1998:08:01 12:34:56", sub.GetString(ExifDirectoryBase.TagDateTimeOriginal));
        Assert.Equal("1998:08:01 12:34:56", sub.GetString(ExifDirectoryBase.TagDateTimeDigitized));
        Assert.Equal("1998:08:01 12:34:56", ifd0.GetString(ExifDirectoryBase.TagDateTime));
        Assert.Equal(ExifBuilder.Model, ifd0.GetString(ExifDirectoryBase.TagModel));   // 其它条目还在
        Assert.Equal(100, sub.GetInt32(ExifDirectoryBase.TagExifImageWidth));
        Assert.Equal(1, ifd0.GetInt32(ExifDirectoryBase.TagOrientation));
        var gps = Gps(r)!.Value;
        Assert.Equal(-33.856812, gps.Latitude, 5);
        Assert.Equal(151.215307, gps.Longitude, 5);
    }

    [Fact]
    public void ReplacesExistingGps_ThenRemovesIt()
    {
        var withGps = ExifBlock.ApplyOverrides(ExifBuilder.Tiff(), new ExifOverrides(Location: (35.7796, 139.9036)))!;
        var moved = ExifBlock.ApplyOverrides(withGps, new ExifOverrides(Location: (41.8902, -12.4922)))!;
        var g = Gps(moved)!.Value;
        Assert.Equal(41.8902, g.Latitude, 5);
        Assert.Equal(-12.4922, g.Longitude, 5);
        Assert.Single(Read(moved).OfType<GpsDirectory>());

        var removed = ExifBlock.ApplyOverrides(moved, new ExifOverrides(RemoveLocation: true))!;
        Assert.Empty(Read(removed).OfType<GpsDirectory>());
        Assert.Equal(ExifBuilder.DateTaken, Read(removed).OfType<ExifSubIfdDirectory>().Single().GetString(ExifDirectoryBase.TagDateTimeOriginal));
    }

    [Fact]
    public void NoExifAtAll_StartsFromEmpty()
    {
        var r = ExifBlock.ApplyOverrides(ExifBlock.Empty(), new ExifOverrides(NewTime, (35.0116, 135.7681)))!;
        Assert.Equal("1998:08:01 12:34:56", Read(r).OfType<ExifSubIfdDirectory>().Single().GetString(ExifDirectoryBase.TagDateTimeOriginal));
        Assert.Equal(35.0116, Gps(r)!.Value.Latitude, 5);
        // 只改时间、没有 GPS 的空 EXIF：不会凭空多出 GPS
        Assert.Empty(Read(ExifBlock.ApplyOverrides(ExifBlock.Empty(), new ExifOverrides(NewTime))!).OfType<GpsDirectory>());
    }

    [Fact]
    public void NoChanges_ReturnsSameBytes_AndRejectsNonTiff()
    {
        var tiff = ExifBuilder.Tiff();
        Assert.Same(tiff, ExifBlock.ApplyOverrides(tiff, new ExifOverrides()));
        Assert.Null(ExifBlock.ApplyOverrides([1, 2, 3, 4, 5, 6, 7, 8], new ExifOverrides(NewTime)));
    }

    [Fact]
    public void From_OnlyUserValues()
    {
        DateLocationState S(long? ut, UserLocationState st, double? ulat = null, double? ulon = null) =>
            new(1, NewTime.Ticks, TakenAtSource.ExifOriginal, 1, 2, ut, ulat, ulon, st);

        Assert.Null(ExifOverrides.From(S(null, UserLocationState.None)));
        Assert.Equal(new ExifOverrides(NewTime), ExifOverrides.From(S(NewTime.Ticks, UserLocationState.None)));
        Assert.Equal(new ExifOverrides(Location: (3, 4)), ExifOverrides.From(S(null, UserLocationState.Set, 3, 4)));
        Assert.Equal(new ExifOverrides(Location: (3, 4)), ExifOverrides.From(S(null, UserLocationState.Suggested, 3, 4)));
        Assert.Equal(new ExifOverrides(RemoveLocation: true), ExifOverrides.From(S(null, UserLocationState.Removed)));
    }
}
