using SmartPhoto.Core;
using SmartPhoto.Core.Metadata;

namespace SmartPhoto.Tests;

/// <summary>文件名里的日期（docs/design/date-location.md 3.2）。</summary>
public sealed class FileNameDateTests
{
    private static readonly DateTime s_mtime = new(2021, 3, 25, 9, 41, 7);

    [Theory]
    [InlineData("2020-12-04 161108.png", 2020, 12, 4, 16, 11, 8)]
    [InlineData("2021-02-03 122148(1).jpg", 2021, 2, 3, 12, 21, 48)]
    [InlineData("Screenshot 2024-11-28 010337.png", 2024, 11, 28, 1, 3, 37)]
    [InlineData("photo_2024-12-22_00-10-22.jpg", 2024, 12, 22, 0, 10, 22)]
    [InlineData("Snipaste_2024-12-19_20-10-07.png", 2024, 12, 19, 20, 10, 7)]
    [InlineData("IMG_20200101_120000.jpg", 2020, 1, 1, 12, 0, 0)]
    [InlineData("VID_20190704T083015.mp4", 2019, 7, 4, 8, 30, 15)]
    [InlineData(@"C:\x\2010.05.06 07.08.09.jpg", 2010, 5, 6, 7, 8, 9)]
    public void DateAndTime(string name, int y, int mo, int d, int h, int mi, int s)
    {
        Assert.True(FileNameDate.TryParse(name, s_mtime, out var dt));
        Assert.Equal(new DateTime(y, mo, d, h, mi, s), dt);
    }

    [Fact]
    public void DateOnly_NoonUnlessModifiedSameDay()
    {
        Assert.True(FileNameDate.TryParse("2023-05-03.jpg", s_mtime, out var dt));
        Assert.Equal(new DateTime(2023, 5, 3, 12, 0, 0), dt);

        Assert.True(FileNameDate.TryParse("IMG_20210325.jpg", s_mtime, out dt));
        Assert.Equal(s_mtime, dt);   // 同一天：借文件修改时间的时分秒
    }

    [Fact]
    public void UnixMillis_ToLocalTime()
    {
        Assert.True(FileNameDate.TryParse("mmexport1448631398845.jpg", s_mtime, out var dt));
        var expected = DateTimeOffset.FromUnixTimeMilliseconds(1448631398845).ToLocalTime().DateTime;
        Assert.Equal(expected, dt);
        Assert.Equal(DateTimeKind.Unspecified, dt.Kind);
    }

    [Theory]
    [InlineData("IMG_1235.PNG")]                 // 短编号
    [InlineData("D_001.jpg")]
    [InlineData("KUwa_2013_023.jpg")]            // 只有年份
    [InlineData("Discover Japan 2018-10-351.jpg")]   // 日不对
    [InlineData("2021-02-30 101010.jpg")]        // 2 月没有 30 日
    [InlineData("1985-06-01.jpg")]               // 太早
    [InlineData("2099-01-01.jpg")]               // 将来
    [InlineData("order 120230503991.jpg")]       // 长数字里的一段
    [InlineData("屏幕截图(3).png")]
    public void NotADate(string name) => Assert.False(FileNameDate.TryParse(name, s_mtime, out _));

    [Fact]
    public void Apply_OnlyWhenNoCaptureTime()
    {
        var utc = new DateTime(2021, 3, 25, 0, 41, 7, DateTimeKind.Utc);
        var fallback = new PhotoMetadata { TakenAt = s_mtime, TakenAtSource = TakenAtSource.FileModified };
        var fixedUp = FileNameDate.Apply(fallback, "2020-12-04 161108.png", utc);
        Assert.Equal(TakenAtSource.FileName, fixedUp.TakenAtSource);
        Assert.Equal(new DateTime(2020, 12, 4, 16, 11, 8), fixedUp.TakenAt);

        var exif = new PhotoMetadata { TakenAt = new DateTime(2022, 1, 1), TakenAtSource = TakenAtSource.ExifOriginal };
        Assert.Same(exif, FileNameDate.Apply(exif, "2020-12-04 161108.png", utc));
        Assert.Same(fallback, FileNameDate.Apply(fallback, "IMG_1235.PNG", utc));
    }
}
