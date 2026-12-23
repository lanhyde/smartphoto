using SmartPhoto.Core.Duplicates;

namespace SmartPhoto.Tests;

/// <summary>
/// pHash 和清晰度。图都是现场生成的（平滑的随机「风景」），不往仓库里放照片。
/// 阈值来自第 0 步：「不同版本」≤ 4；随机两张照片 ≤ 20 的只占 0.6%。
/// </summary>
public sealed class PerceptualHashTests
{
    private const int W = 240, H = 180;

    /// <summary>平滑的随机图：8×6 的随机格点做双线性插值，再叠一层细一点的 16×12，像一张模糊的风景。</summary>
    private static byte[] Scene(int seed, int width = W, int height = H)
    {
        var rnd = new Random(seed);
        double[,] coarse = Grid(rnd, 9, 7), fine = Grid(rnd, 17, 13);
        var px = new byte[width * height];
        for (int y = 0; y < height; y++)
            for (int x = 0; x < width; x++)
            {
                double u = (double)x / (width - 1), v = (double)y / (height - 1);
                double val = 0.75 * Sample(coarse, u, v) + 0.25 * Sample(fine, u, v);
                px[y * width + x] = (byte)Math.Clamp(val * 255, 0, 255);
            }
        return px;

        static double[,] Grid(Random r, int gw, int gh)
        {
            var g = new double[gw, gh];
            for (int i = 0; i < gw; i++) for (int j = 0; j < gh; j++) g[i, j] = r.NextDouble();
            return g;
        }

        static double Sample(double[,] g, double u, double v)
        {
            double fx = u * (g.GetLength(0) - 1), fy = v * (g.GetLength(1) - 1);
            int x0 = Math.Min((int)fx, g.GetLength(0) - 2), y0 = Math.Min((int)fy, g.GetLength(1) - 2);
            double tx = fx - x0, ty = fy - y0;
            return (g[x0, y0] * (1 - tx) + g[x0 + 1, y0] * tx) * (1 - ty) + (g[x0, y0 + 1] * (1 - tx) + g[x0 + 1, y0 + 1] * tx) * ty;
        }
    }

    private static ulong Hash(byte[] px, int width = W, int height = H)
    {
        var r = PerceptualHash.FromGray(px, width, height);
        Assert.True(r.Comparable);
        return r.Hash;
    }

    /// <summary>最近邻缩小（模拟导出的小图，比面积平均更粗糙）。</summary>
    private static byte[] Shrink(byte[] px, int nw, int nh)
    {
        var o = new byte[nw * nh];
        for (int y = 0; y < nh; y++)
            for (int x = 0; x < nw; x++)
                o[y * nw + x] = px[(y * H / nh) * W + x * W / nw];
        return o;
    }

    [Fact]
    public void SameImage_DistanceZero()
    {
        var px = Scene(1);
        Assert.Equal(0, PerceptualHash.Distance(Hash(px), Hash((byte[])px.Clone())));
    }

    [Fact]
    public void Hash_HasDcBitClearAnd31Ones()
    {
        // 第 0 位（直流分量）不参加；63 个交流系数按中位数切分 → 31 个 1，所以距离总是偶数
        for (int seed = 1; seed <= 20; seed++)
        {
            var h = Hash(Scene(seed));
            Assert.Equal(0UL, h & 1);
            Assert.Equal(31, System.Numerics.BitOperations.PopCount(h));
        }
    }

    [Theory]
    [InlineData(120, 90)]
    [InlineData(80, 60)]
    [InlineData(57, 43)]
    public void ShrunkCopy_IsAVersion(int nw, int nh)
    {
        var px = Scene(2);
        Assert.InRange(PerceptualHash.Distance(Hash(px), Hash(Shrink(px, nw, nh), nw, nh)), 0, PerceptualHash.VersionMaxDistance);
    }

    [Fact]
    public void Requantized_Brightened_AndNoisy_AreVersions()
    {
        var px = Scene(3);
        var h = Hash(px);
        var rnd = new Random(7);
        var quant = px.Select(v => (byte)(v / 16 * 16 + 8)).ToArray();                       // 重新量化（重压缩的效果）
        var bright = px.Select(v => (byte)Math.Min(255, v + 20)).ToArray();                 // 整体调亮
        var noisy = px.Select(v => (byte)Math.Clamp(v + rnd.Next(-6, 7), 0, 255)).ToArray(); // 轻微噪点
        Assert.InRange(PerceptualHash.Distance(h, Hash(quant)), 0, PerceptualHash.VersionMaxDistance);
        Assert.InRange(PerceptualHash.Distance(h, Hash(bright)), 0, PerceptualHash.VersionMaxDistance);
        Assert.InRange(PerceptualHash.Distance(h, Hash(noisy)), 0, PerceptualHash.VersionMaxDistance);
    }

    [Fact]
    public void DifferentImages_AreFarApart()
    {
        var hashes = Enumerable.Range(100, 12).Select(s => Hash(Scene(s))).ToArray();
        for (int i = 0; i < hashes.Length; i++)
            for (int j = i + 1; j < hashes.Length; j++)
                Assert.True(PerceptualHash.Distance(hashes[i], hashes[j]) > 12, $"{i} 和 {j} 太像");
    }

    [Fact]
    public void FlatImage_IsNotComparable()
    {
        Assert.False(PerceptualHash.FromGray(Enumerable.Repeat((byte)128, W * H).ToArray(), W, H).Comparable);
        // 几乎全黑（口袋里拍的）：只有很弱的起伏
        var dark = Scene(4).Select(v => (byte)(v / 32)).ToArray();
        Assert.False(PerceptualHash.FromGray(dark, W, H).Comparable);
    }

    private static FineHash Fine(byte[] px, int width = W, int height = H) => PerceptualHash.FromGray(px, width, height).Fine;

    [Fact]
    public void FineHash_HasDcBitClearAnd127Ones_AndRoundTripsBytes()
    {
        var f = Fine(Scene(8));
        Assert.Equal(0UL, f.P0 & 1);
        Assert.Equal(127, FineHash.Distance(f, default));
        Assert.Equal(f, FineHash.FromBytes(f.ToBytes()));
        Assert.Throws<ArgumentException>(() => FineHash.FromBytes(new byte[31]));
    }

    [Fact]
    public void FineHash_CopiesClose_DifferentImagesFar()
    {
        var px = Scene(9);
        var rnd = new Random(3);
        var noisy = px.Select(v => (byte)Math.Clamp(v + rnd.Next(-6, 7), 0, 255)).ToArray();
        Assert.InRange(FineHash.Distance(Fine(px), Fine(Shrink(px, 120, 90), 120, 90)), 0, PerceptualHash.VersionMaxFineDistance);
        Assert.InRange(FineHash.Distance(Fine(px), Fine(noisy)), 0, PerceptualHash.VersionMaxFineDistance);
        Assert.True(FineHash.Distance(Fine(px), Fine(Scene(10))) > 60);
    }

    [Fact]
    public void AreaResize_AveragesBlocks()
    {
        // 4×2 → 2×1：每个目标像素是 2×2 块的平均
        byte[] px = [0, 100, 200, 200,
                     100, 200, 0, 40];
        var r = GrayPixels.AreaResize(px, 4, 2, 2, 1);
        Assert.Equal(100, r[0], 6);
        Assert.Equal(110, r[1], 6);

        // 非整数倍：3 → 2，权重按覆盖比例；整体平均不变
        byte[] row = [30, 60, 90];
        var r2 = GrayPixels.AreaResize(row, 3, 1, 2, 1);
        Assert.Equal((30 + 60 * 0.5) / 1.5, r2[0], 6);
        Assert.Equal((60 * 0.5 + 90) / 1.5, r2[1], 6);
    }

    [Fact]
    public void FromBgra_UsesLuma()
    {
        byte[] bgra = [255, 255, 255, 255, 0, 0, 0, 255, 0, 0, 255, 255, 0, 255, 0, 255];   // 白、黑、红、绿
        var g = GrayPixels.FromBgra(bgra, 4, 1);
        Assert.Equal(255, g[0]);
        Assert.Equal(0, g[1]);
        Assert.InRange(g[2], 75, 77);     // 0.299 × 255
        Assert.InRange(g[3], 149, 151);   // 0.587 × 255
    }

    [Fact]
    public void Sharpness_BlurredCopyScoresLower()
    {
        var rnd = new Random(5);
        // 带细节的图：场景 + 高频纹理
        var px = Scene(6).Select(v => (byte)Math.Clamp(v + rnd.Next(-40, 41), 0, 255)).ToArray();
        var blurred = new byte[px.Length];
        for (int y = 0; y < H; y++)
            for (int x = 0; x < W; x++)
            {
                int s = 0, n = 0;
                for (int dy = -2; dy <= 2; dy++)
                    for (int dx = -2; dx <= 2; dx++)
                    {
                        int yy = y + dy, xx = x + dx;
                        if (yy < 0 || yy >= H || xx < 0 || xx >= W) continue;
                        s += px[yy * W + xx]; n++;
                    }
                blurred[y * W + x] = (byte)(s / n);
            }
        double sharp = Sharpness.LaplacianVariance(px, W, H), soft = Sharpness.LaplacianVariance(blurred, W, H);
        Assert.True(sharp > soft * 5, $"清晰 {sharp:F0}，模糊 {soft:F0}");
        Assert.Equal(0, Sharpness.LaplacianVariance(Enumerable.Repeat((byte)90, 100).ToArray(), 10, 10));
        Assert.Equal(0, Sharpness.LaplacianVariance([1, 2, 3, 4], 2, 2));
    }
}
