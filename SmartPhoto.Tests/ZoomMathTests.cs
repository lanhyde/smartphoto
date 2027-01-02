using SmartPhoto.Core.Viewing;

namespace SmartPhoto.Tests;

public class ZoomMathTests
{
    [Theory]
    [InlineData(4)]
    [InlineData(13.7)]
    public void Slider_RoundTrips_AndCoversRange(double max)
    {
        Assert.Equal(1, ZoomMath.FromSlider(0, max), 6);
        Assert.Equal(max, ZoomMath.FromSlider(1, max), 6);
        Assert.Equal(Math.Sqrt(max), ZoomMath.FromSlider(0.5, max), 6);
        for (double p = 0; p <= 1; p += 0.1) Assert.Equal(p, ZoomMath.ToSlider(ZoomMath.FromSlider(p, max), max), 6);
        Assert.Equal(1, ZoomMath.ToSlider(max * 2, max));
        Assert.Equal(0, ZoomMath.ToSlider(0.9, max));
    }

    [Fact]
    public void Slider_NoRange() => Assert.Equal((1.0, 0.0), (ZoomMath.FromSlider(0.7, 1), ZoomMath.ToSlider(1, 1)));

    [Theory]
    [InlineData(1, 4, 25)]      // 大图适应窗口
    [InlineData(4, 4, 100)]
    [InlineData(1, 0.5, 200)]   // 小图铺满窗口
    [InlineData(1, 0, 100)]
    public void Percent(double zoom, double oneToOne, int expected) => Assert.Equal(expected, ZoomMath.Percent(zoom, oneToOne));

    [Fact]
    public void Next_StopsAtOneToOne_AndEnds()
    {
        Assert.Equal(1.25, ZoomMath.Next(1, true, 8, 4));
        Assert.Equal(4, ZoomMath.Next(3.5, true, 8, 4));
        Assert.Equal(5, ZoomMath.Next(4, true, 8, 4));
        Assert.Equal(4, ZoomMath.Next(4.5, false, 8, 4));
        Assert.Equal(3.2, ZoomMath.Next(4, false, 8, 4), 6);
        Assert.Equal(8, ZoomMath.Next(7.9, true, 8, 4));
        Assert.Equal(1, ZoomMath.Next(1.1, false, 8, 4));
        // ScrollViewer 的倍数是 float：差一点点也算已经在 1:1
        Assert.True(ZoomMath.Next(3.9999998, true, 8, 4) > 4.9);
    }

    [Fact]
    public void Toggle_BetweenFitAndOneToOne()
    {
        Assert.Equal(4, ZoomMath.Toggle(1, 8, 4));
        Assert.Equal(1, ZoomMath.Toggle(4.00001, 8, 4));
        Assert.Equal(4, ZoomMath.Toggle(6, 8, 4));
        Assert.Equal(2, ZoomMath.Toggle(1, 4, 0.5));
        Assert.Equal(1, ZoomMath.Toggle(2, 4, 0.5));
    }

    [Fact]
    public void CenterOffset_KeepsCenter()
    {
        // 从适应窗口放大：看图的正中
        Assert.Equal(500, ZoomMath.CenterOffset(0, 1000, 1000, 1, 2));
        // 比窗口窄的方向：没超出窗口就不滚
        Assert.Equal(0, ZoomMath.CenterOffset(0, 1000, 400, 1, 2));
        Assert.Equal(100, ZoomMath.CenterOffset(0, 1000, 400, 1, 3));
        // 放大状态下继续放大：正中的点不动
        double a = 700, b = ZoomMath.CenterOffset(a, 1000, 1000, 2, 4);
        Assert.Equal((a + 500) / 2, (b + 500) / 4, 6);
        // 缩小到边上：不留空
        Assert.Equal(0, ZoomMath.CenterOffset(0, 1000, 1000, 2, 1.5));
        Assert.Equal(0, ZoomMath.CenterOffset(3000, 1000, 1000, 4, 1));
    }
}
