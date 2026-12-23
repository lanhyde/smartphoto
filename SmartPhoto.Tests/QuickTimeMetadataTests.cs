using SmartPhoto.Core;
using SmartPhoto.Core.Metadata;
using SmartPhoto.Tests.Support;
using static SmartPhoto.Tests.Support.QuickTimeBuilder;

namespace SmartPhoto.Tests;

public sealed class QuickTimeMetadataTests : IDisposable
{
    private readonly TempDir _dir = new();
    public void Dispose() => _dir.Dispose();

    [Fact]
    public void IPhoneMov_ReadsAllFields()
    {
        var info = QuickTimeMetadata.TryRead(_dir.Write("a.mov", Mov(CidA)));

        Assert.NotNull(info);
        Assert.Equal(CidA, info.ContentId);
        Assert.Equal(3000, info.DurationMs);
        Assert.Equal(new DateTimeOffset(2019, 6, 2, 22, 12, 33, TimeSpan.FromHours(8)), info.CreationDate);
        Assert.Equal("Apple", info.Make);
        Assert.Equal("iPhone XS", info.Model);
        Assert.InRange(info.Latitude!.Value, 31.230, 31.231);
        Assert.InRange(info.Longitude!.Value, 121.473, 121.474);
    }

    [Fact]
    public void PortraitMatrix_SwapsDisplaySize()
    {
        var info = QuickTimeMetadata.TryRead(_dir.Write("p.mov", Mov(rotate: true)))!;
        Assert.Equal((1080, 1920), (info.Width, info.Height));

        var land = QuickTimeMetadata.TryRead(_dir.Write("l.mov", Mov(rotate: false)))!;
        Assert.Equal((1920, 1080), (land.Width, land.Height));
    }

    [Fact]
    public void MetaInsideUdta_FullBox_AndLargeMdatSkipped()
    {
        var info = QuickTimeMetadata.TryRead(_dir.Write("b.mov", Mov(CidB, inUdta: true, bigMdat: true)));
        Assert.Equal(CidB, info?.ContentId);
    }

    [Fact]
    public void MoovBeforeMdat_WithoutContentId()
    {
        var info = QuickTimeMetadata.TryRead(_dir.Write("c.mp4", Mov(null, moovFirst: true)));
        Assert.NotNull(info);
        Assert.Null(info.ContentId);
        Assert.Equal(3000, info.DurationMs);
    }

    [Fact]
    public void AndroidMp4_UsesMvhdTimeAndUdtaLocation()
    {
        var info = QuickTimeMetadata.TryRead(_dir.Write("v.mp4", AndroidMp4(12_345)))!;
        Assert.Equal(12_345, info.DurationMs);
        Assert.Null(info.CreationDate);
        Assert.NotNull(info.MovieCreatedUtc);
        Assert.InRange(info.Latitude!.Value, 22.54, 22.55);
        Assert.Equal((1280, 720), (info.Width, info.Height));
    }

    [Fact]
    public void BrokenOrTruncatedFiles_ReturnNullWithoutThrowing()
    {
        Assert.Null(QuickTimeMetadata.TryRead(_dir.Write("d.mov", [1, 2, 3])));
        var truncated = Mov(CidA);
        Array.Resize(ref truncated, truncated.Length - 20);
        Assert.Null(QuickTimeMetadata.TryRead(_dir.Write("e.mov", truncated)));
        Assert.Null(QuickTimeMetadata.TryRead(_dir.File("missing.mov")));
    }

    [Theory]
    [InlineData("2019-06-02T22:12:33+0800", 22, 8)]
    [InlineData("2019-06-02T22:12:33+08:00", 22, 8)]
    [InlineData("2019-06-02T22:12:33Z", 22, 0)]
    [InlineData("2019-06-02T22:12:33.5-0500", 22, -5)]
    public void ParseCreationDate_AcceptsCommonOffsets(string s, int hour, int offsetHours)
    {
        var d = QuickTimeMetadata.ParseCreationDate(s);
        Assert.NotNull(d);
        Assert.Equal(hour, d.Value.Hour);
        Assert.Equal(TimeSpan.FromHours(offsetHours), d.Value.Offset);
    }

    [Theory]
    [InlineData("+31.2304+121.4737+010.000/", 31.2304, 121.4737)]
    [InlineData("-33.8688+151.2093/", -33.8688, 151.2093)]
    public void ParseIso6709(string s, double lat, double lon)
    {
        var (la, lo) = QuickTimeMetadata.ParseIso6709(s);
        Assert.Equal(lat, la!.Value, 4);
        Assert.Equal(lon, lo!.Value, 4);
    }

    [Theory]
    [InlineData("+00.0000+000.0000/")]
    [InlineData("garbage")]
    [InlineData("")]
    public void ParseIso6709_RejectsZeroAndGarbage(string s) =>
        Assert.Equal((null, null), QuickTimeMetadata.ParseIso6709(s));
}

public sealed class VideoMetadataReaderTests : IDisposable
{
    private readonly TempDir _dir = new();
    public void Dispose() => _dir.Dispose();

    [Fact]
    public void IPhoneCreationDate_IsLocalWallClock()
    {
        // iPhone 的 creationdate 本身就是拍摄地的当地时间，和照片的 EXIF 时间一致，不做时区换算
        var info = QuickTimeMetadata.TryRead(_dir.Write("a.mov", Mov(CidA)))!;
        var m = VideoMetadataReader.FromInfo(info, DateTime.UtcNow);
        Assert.Equal(new DateTime(2019, 6, 2, 22, 12, 33), m.TakenAt);
        Assert.Equal(TakenAtSource.VideoCreationDate, m.TakenAtSource);
        Assert.Equal(3000, m.DurationMs);
        Assert.Equal(CidA, m.ContentId);
        Assert.Equal(1, m.Orientation);
    }

    [Fact]
    public void WithoutCreationDate_MvhdUtcConvertedToLocal()
    {
        var info = QuickTimeMetadata.TryRead(_dir.Write("v.mp4", AndroidMp4(5000)))!;
        var m = VideoMetadataReader.FromInfo(info, DateTime.UtcNow);
        Assert.Equal(TakenAtSource.VideoMovieHeader, m.TakenAtSource);
        Assert.Equal(info.MovieCreatedUtc!.Value.ToLocalTime(), m.TakenAt);
    }

    [Fact]
    public void Unreadable_FallsBackToFileTime()
    {
        var mtime = new DateTime(2020, 1, 1, 0, 0, 0, DateTimeKind.Utc);
        var m = VideoMetadataReader.Read(_dir.Write("bad.mov", [1, 2, 3]), mtime, out var ok);
        Assert.False(ok);
        Assert.Equal(TakenAtSource.FileModified, m.TakenAtSource);
        Assert.Equal(mtime.ToLocalTime(), m.TakenAt);
    }
}

public sealed class SupportedFormatsTests
{
    [Theory]
    [InlineData("a.JPG", "jpg", false)]
    [InlineData("a.heif", "heic", false)]
    [InlineData("clip.MOV", "mov", true)]
    [InlineData("clip.m4v", "mp4", true)]
    [InlineData("clip.mp4", "mp4", true)]
    public void KnownFormats(string name, string format, bool video)
    {
        Assert.True(SupportedFormats.TryGetFormat(name, out var f));
        Assert.Equal(format, f);
        Assert.Equal(video, SupportedFormats.IsVideo(f));
    }

    [Theory]
    [InlineData("notes.txt")]
    [InlineData("noext")]
    [InlineData("sidecar.xmp")]   // RAW 现在收了（RawTests）
    public void UnknownFormats(string name) => Assert.False(SupportedFormats.TryGetFormat(name, out _));
}
