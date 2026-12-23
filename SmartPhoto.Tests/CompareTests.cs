using SmartPhoto.Core.Compare;

namespace SmartPhoto.Tests;

/// <summary>对比视图（docs/design/compare.md）：同步换算、格子排列、最清晰。</summary>
public sealed class CompareTests
{
    // 两格一样大：900×800 DIP
    private const double VW = 900, VH = 800;

    [Fact]
    public void Read_FitIsCentered_ZoomedReadsCenter()
    {
        // 4000×3000 放进 900×800：适应 0.225，宿主 900×675
        var fit = CompareSync.Read(4000, 3000, VW, VH, 1, 0, 0);
        Assert.Equal(new CompareViewport(0.5, 0.5, 1, 0.225), fit);
        // 放大 4 倍：3600×2700；偏移 (1350, 950) → 中心 (1800, 1350) = 正中
        var z = CompareSync.Read(4000, 3000, VW, VH, 4, 1350, 950);
        Assert.Equal(0.5, z.CenterX, 9);
        Assert.Equal(0.5, z.CenterY, 9);
        Assert.Equal(0.9, z.PixelScale, 9);
        // 挪到左上角：中心 (450, 400) / (3600, 2700)
        var corner = CompareSync.Read(4000, 3000, VW, VH, 4, 0, 0);
        Assert.Equal(450 / 3600.0, corner.CenterX, 9);
        Assert.Equal(400 / 2700.0, corner.CenterY, 9);
    }

    [Fact]
    public void SameSize_FollowsExactly()
    {
        foreach (var (zoom, ox, oy) in new[] { (1.0, 0.0, 0.0), (2.5, 300.0, 200.0), (4.0, 0.0, 1900.0), (8.0, 6300.0, 4600.0) })
        {
            var v = CompareSync.Read(4000, 3000, VW, VH, zoom, ox, oy);
            var (z, x, y) = CompareSync.Apply(v, CompareSync.FitScale(4000, 3000, VW, VH), 4000, 3000, VW, VH, 20);
            Assert.Equal(zoom, z, 9);
            Assert.Equal(ox, x, 6);
            Assert.Equal(oy, y, 6);
        }
    }

    [Fact]
    public void DifferentSizes_FitStaysFit_OneToOneMatchesPixels()
    {
        double fitA = CompareSync.FitScale(4000, 3000, VW, VH), fitB = CompareSync.FitScale(3000, 2250, VW, VH);
        // 源格适应格子：另一格也适应格子（大小不同也不放大）
        Assert.Equal(1, CompareSync.TargetZoom(1, fitA, fitB), 9);
        Assert.Equal(1, CompareSync.TargetZoom(1, fitB, fitA), 9);
        // 源格到了 1:1（4000 宽的照片放大 1 / 0.225 倍）：3000 宽的那张也到原始像素的 1:1
        double oneA = 1 / fitA;
        var zB = CompareSync.TargetZoom(oneA, fitA, fitB);
        Assert.Equal(1.0, zB * fitB, 9);
        // 中间连续、单调
        double prev = 1;
        for (double z = 1; z <= oneA; z += 0.05)
        {
            double t = CompareSync.TargetZoom(z, fitA, fitB);
            Assert.True(t >= prev - 1e-9 && t - prev < 0.2, $"z={z} t={t} prev={prev}");
            prev = t;
        }
    }

    [Fact]
    public void LandscapeAndPortrait_SameRelativePoint()
    {
        // 横的 4000×3000 放大到 1:1、看右下 (0.8, 0.7)；竖的 3000×4000 也看自己的 (0.8, 0.7)
        double fitA = CompareSync.FitScale(4000, 3000, VW, VH);
        var view = new CompareViewport(0.8, 0.7, 1 / fitA, 1);
        var (z, x, y) = CompareSync.Apply(view, fitA, 3000, 4000, VW, VH, 50);
        var back = CompareSync.Read(3000, 4000, VW, VH, z, x, y);
        Assert.Equal(0.8, back.CenterX, 6);
        Assert.Equal(0.7, back.CenterY, 6);
        Assert.Equal(1.0, back.PixelScale, 6);
    }

    [Fact]
    public void Apply_ClampsAtEdgesAndMaxZoom()
    {
        double fit = CompareSync.FitScale(4000, 3000, VW, VH);
        // 看最右下角：挪到边为止，不露背景
        var (z, x, y) = CompareSync.Apply(new CompareViewport(1, 1, 4, 0.9), fit, 4000, 3000, VW, VH, 20);
        Assert.Equal(3600 - VW, x, 6);
        Assert.Equal(2700 - VH, y, 6);
        // 放大倍数不超过这一格的上限
        var (z2, _, _) = CompareSync.Apply(new CompareViewport(0.5, 0.5, 30, 6.75), fit, 4000, 3000, VW, VH, 8);
        Assert.Equal(8, z2);
        Assert.Equal(4, z);
    }

    [Fact]
    public void OneToOne_UsesRasterScale()
    {
        // 4000 宽放进 900 DIP，屏幕 150%：1:1 要 4000 / (900 × 1.5)
        Assert.Equal(4000 / 1350.0, CompareSync.OneToOneZoom(4000, 3000, VW, VH, 1.5), 9);
        // 比格子小的照片：不缩小
        Assert.Equal(1, CompareSync.OneToOneZoom(400, 300, VW, VH, 1));
    }

    [Theory]
    [InlineData(2, 2, 1)]
    [InlineData(3, 3, 1)]
    [InlineData(4, 2, 2)]
    public void Cells_ColumnsAndRows(int n, int cols, int rows)
    {
        var cells = CompareLayout.Cells(n, 1000, 600, 10);
        Assert.Equal(n, cells.Count);
        double w = (1000 - 10 * (cols - 1)) / (double)cols, h = (600 - 10 * (rows - 1)) / (double)rows;
        Assert.All(cells, c => { Assert.Equal(w, c.Width, 9); Assert.Equal(h, c.Height, 9); });
        Assert.Equal(0, cells[0].X);
        Assert.Equal(1000, cells[cols - 1].X + w, 9);
        Assert.Equal(600, cells[^1].Y + h, 9);
        // 不重叠
        for (int i = 0; i < n; i++)
            for (int j = i + 1; j < n; j++)
                Assert.True(cells[i].X + cells[i].Width <= cells[j].X + 1e-9 || cells[j].X + cells[j].Width <= cells[i].X + 1e-9
                    || cells[i].Y + cells[i].Height <= cells[j].Y + 1e-9 || cells[j].Y + cells[j].Height <= cells[i].Y + 1e-9);
    }

    [Fact]
    public void Sharpest_NeedsClearMargin()
    {
        Assert.Equal(1, CompareLayout.Sharpest([100, 150, 120]));
        Assert.Null(CompareLayout.Sharpest([100, 105]));            // 差不到 10%
        Assert.Equal(0, CompareLayout.Sharpest([110, 100]));        // 正好 10%
        Assert.Null(CompareLayout.Sharpest([100, null, 300]));      // 有没算出来的
        Assert.Null(CompareLayout.Sharpest([0, 0]));
        Assert.Null(CompareLayout.Sharpest([42]));
    }
}
