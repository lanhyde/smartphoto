using SmartPhoto.Core.Editing;

namespace SmartPhoto.Tests;

/// <summary>多张照片一起改时间（docs/design/date-location.md 3.3）。</summary>
public sealed class DateAdjustTests
{
    private static readonly (long, DateTime)[] s_photos =
    [
        (3, new DateTime(2021, 3, 25, 10, 0, 30)),
        (1, new DateTime(2021, 3, 25, 9, 0, 0)),
        (2, new DateTime(2021, 3, 26, 9, 0, 0)),
    ];

    [Fact]
    public void Shift_MovesEarliestToTarget_KeepingIntervals()
    {
        var r = DateAdjust.Shift(s_photos, new DateTime(2020, 12, 31, 17, 0, 0)).ToDictionary(x => x.Id, x => x.TakenAt);
        Assert.Equal(new DateTime(2020, 12, 31, 17, 0, 0), r[1]);
        Assert.Equal(new DateTime(2020, 12, 31, 18, 0, 30), r[3]);
        Assert.Equal(new DateTime(2021, 1, 1, 17, 0, 0), r[2]);   // 跨年
        Assert.All(r.Values, t => Assert.Equal(DateTimeKind.Unspecified, t.Kind));
    }

    [Fact]
    public void SameDay_KeepsOrder_OneSecondApart()
    {
        var input = s_photos.Append((0L, new DateTime(2021, 3, 25, 9, 0, 0))).ToArray();   // 和 id 1 同一时间：按 id
        var r = DateAdjust.SameDay(input, new DateTime(1998, 8, 1, 12, 0, 0));
        Assert.Equal([0L, 1, 3, 2], r.Select(x => x.Id));
        Assert.Equal(new DateTime(1998, 8, 1, 12, 0, 0), r[0].TakenAt);
        Assert.Equal(new DateTime(1998, 8, 1, 12, 0, 3), r[3].TakenAt);
    }

    [Theory]
    [InlineData(0, 0, 20, "不变")]
    [InlineData(0, 7, 58, "+7 小时 58 分")]
    [InlineData(-3, -2, 0, "-3 天 2 小时")]
    [InlineData(400, 1, 5, "+1 年 35 天 1 小时")]
    public void DescribeDelta(int days, int hours, int minutesOrSeconds, string expected)
    {
        var delta = expected == "不变" ? TimeSpan.FromSeconds(minutesOrSeconds) : new TimeSpan(days, hours, minutesOrSeconds, 0);
        Assert.Equal(expected, DateAdjust.DescribeDelta(delta));
    }

    [Fact]
    public void Empty_ReturnsEmpty()
    {
        Assert.Empty(DateAdjust.Shift([], DateTime.Now));
        Assert.Empty(DateAdjust.SameDay([], DateTime.Now));
    }
}
