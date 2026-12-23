using SmartPhoto.Core.Timeline;
using SmartPhoto.Core.Video;

namespace SmartPhoto.Tests;

/// <summary>导出视频时照片怎么放进画面（docs/design/memory-export.md 第 13 节）：铺满还是模糊背景、往脸那边挪、推拉不露边。</summary>
public sealed class FrameFitTests
{
    [Theory]
    // 横画面 1920×1080
    [InlineData(4032, 3024, 1920, 1080, true)]    // 4:3 → 裁掉 1/4，铺满
    [InlineData(1920, 1080, 1920, 1080, true)]    // 一样的形状
    [InlineData(3000, 2000, 1920, 1080, true)]    // 3:2
    [InlineData(3024, 4032, 1920, 1080, false)]   // 竖的 → 模糊背景
    [InlineData(2000, 2000, 1920, 1080, false)]   // 方的
    // 竖画面 1080×1920
    [InlineData(3024, 4032, 1080, 1920, true)]    // 3:4 → 裁掉 1/4，铺满
    [InlineData(1080, 1920, 1080, 1920, true)]    // 竖的录屏 / 视频
    [InlineData(259, 345, 180, 320, true)]        // 3:4 解码时取整了一点（裁掉 25.07%）
    [InlineData(4032, 3024, 1080, 1920, false)]   // 横的 → 模糊背景
    [InlineData(1920, 1080, 1080, 1920, false)]   // 横的视频
    [InlineData(2000, 2000, 1080, 1920, false)]
    public void FillOrBackdrop(double w, double h, double fw, double fh, bool fill)
    {
        var f = FrameFit.For(w, h, fw, fh);
        Assert.Equal(fill, f.Fill);
        // 背景总是盖满画面
        double fit = Math.Min(fw / w, fh / h);
        Assert.True(w * fit * f.BackdropScale >= fw - 1e-6 && h * fit * f.BackdropScale >= fh - 1e-6);
        if (fill)
        {
            Assert.Equal(f.BackdropScale, f.Scale, 9);
            Assert.True(1 - 1 / f.Scale <= FrameFit.MaxCrop + 0.01);
        }
        else Assert.Equal(1, f.Scale);
        Assert.Equal(0, f.ShiftX);
        Assert.Equal(0, f.ShiftY);
    }

    [Fact]
    public void Fill_ShiftsTowardTheFace_UntilTheEdge()
    {
        // 3:4 放进 9:16：盖满后照片 1440×1920，左右各多出 180 像素
        var center = FrameFit.For(3024, 4032, 1080, 1920, (0.5, 0.5));
        Assert.Equal(0, center.ShiftX, 9);
        // 脸在左边 40%：照片往右挪 0.1 × 1440 = 144 像素
        var left = FrameFit.For(3024, 4032, 1080, 1920, (0.4, 0.3));
        Assert.Equal(144 / 1080.0, left.ShiftX, 9);
        Assert.Equal(0, left.ShiftY, 9);   // 竖的方向正好盖满，不能挪
        // 脸在最右边：只挪到边（180 像素），不露出背景
        var right = FrameFit.For(3024, 4032, 1080, 1920, (0.98, 0.5));
        Assert.Equal(-180 / 1080.0, right.ShiftX, 9);
        // 模糊背景时不挪
        var backdrop = FrameFit.For(4032, 3024, 1080, 1920, (0.1, 0.1));
        Assert.False(backdrop.Fill);
        Assert.Equal(0, backdrop.ShiftX);
    }

    [Fact]
    public void KenBurns_OnTopOfShift_NeverShowsTheEdge()
    {
        foreach (var (w, h, fw, fh) in new[] { (3024.0, 4032.0, 1080.0, 1920.0), (4032.0, 3024.0, 1920.0, 1080.0), (3000.0, 2000.0, 1920.0, 1080.0) })
            foreach (var focus in new (double, double)[] { (0, 0), (1, 1), (0.3, 0.8), (0.5, 0.5) })
            {
                var f = FrameFit.For(w, h, fw, fh, focus);
                Assert.True(f.Fill);
                double fit = Math.Min(fw / w, fh / h);
                for (int n = 0; n < 16; n++)
                {
                    var k = KenBurns.For(n);
                    foreach (var p in new[] { 0.0, 0.5, 1.0 })
                    {
                        var layer = new ShowLayer(0, 1, k.StartScale + (k.EndScale - k.StartScale) * p,
                            k.StartX + (k.EndX - k.StartX) * p, k.StartY + (k.EndY - k.StartY) * p);
                        var (scale, x, y) = f.With(layer);
                        double sw = w * fit * scale, sh = h * fit * scale;
                        // 照片四边都在画面外（或正好在边上）
                        Assert.True(Math.Abs(x * fw) <= (sw - fw) / 2 + 1e-6, $"x {w}×{h} {focus} n={n} p={p}");
                        Assert.True(Math.Abs(y * fh) <= (sh - fh) / 2 + 1e-6, $"y {w}×{h} {focus} n={n} p={p}");
                    }
                }
            }
    }

    [Fact]
    public void FocusOf_AreaWeightedCenter()
    {
        Assert.Null(FrameFit.FocusOf([]));
        Assert.Null(FrameFit.FocusOf([(0.1, 0.1, 0, 0.2)]));
        var one = FrameFit.FocusOf([(0.2, 0.1, 0.2, 0.2)])!.Value;
        Assert.Equal(0.3, one.X, 9);
        Assert.Equal(0.2, one.Y, 9);
        // 大脸（面积 4 倍）在左、小脸在右：中点靠近大脸
        var two = FrameFit.FocusOf([(0.0, 0.4, 0.2, 0.2), (0.8, 0.4, 0.1, 0.1)])!.Value;
        Assert.Equal((0.1 * 4 + 0.85 * 1) / 5, two.X, 9);
    }
}
