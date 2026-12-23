using System.Buffers.Binary;
using System.Numerics;

namespace SmartPhoto.Core.Duplicates;

/// <summary>256 位的细哈希（64×64 灰度 → 16×16 低频 DCT）。存数据库时是 32 字节。</summary>
public readonly record struct FineHash(ulong P0, ulong P1, ulong P2, ulong P3)
{
    public const int ByteLength = 32;

    public byte[] ToBytes()
    {
        var b = new byte[ByteLength];
        BinaryPrimitives.WriteUInt64LittleEndian(b.AsSpan(0), P0);
        BinaryPrimitives.WriteUInt64LittleEndian(b.AsSpan(8), P1);
        BinaryPrimitives.WriteUInt64LittleEndian(b.AsSpan(16), P2);
        BinaryPrimitives.WriteUInt64LittleEndian(b.AsSpan(24), P3);
        return b;
    }

    public static FineHash FromBytes(ReadOnlySpan<byte> b)
    {
        if (b.Length != ByteLength) throw new ArgumentException(L($"精细哈希需要 {ByteLength} 字节。"), nameof(b));
        return new FineHash(
            BinaryPrimitives.ReadUInt64LittleEndian(b),
            BinaryPrimitives.ReadUInt64LittleEndian(b[8..]),
            BinaryPrimitives.ReadUInt64LittleEndian(b[16..]),
            BinaryPrimitives.ReadUInt64LittleEndian(b[24..]));
    }

    /// <summary>汉明距离（0–256）。</summary>
    public static int Distance(FineHash a, FineHash b) =>
        BitOperations.PopCount(a.P0 ^ b.P0) + BitOperations.PopCount(a.P1 ^ b.P1)
        + BitOperations.PopCount(a.P2 ^ b.P2) + BitOperations.PopCount(a.P3 ^ b.P3);
}

/// <summary>
/// pHash 算出来的结果。<see cref="Comparable"/> 为 false 时哈希不可靠，不参加「不同版本」和「相似」。
/// <see cref="Hash"/> 是 64 位粗哈希（找配对、判断相似）；<see cref="Fine"/> 是 256 位细哈希（确认「不同版本」）。
/// </summary>
public readonly record struct PerceptualHashResult(ulong Hash, FineHash Fine, bool Comparable);

/// <summary>
/// 感知哈希（pHash），式样书 docs/design/duplicates.md 3.1：
/// 缩到 N×N 灰度 → 二维 DCT → 左上角低频系数 → 和中位数比较。直流分量不参加比较（第 0 位总是 0）。
///   粗哈希：32×32 → 8×8 → 64 位。63 个交流系数按中位数切分，正好 31 个 1，距离总是偶数。
///   细哈希：64×64 → 16×16 → 256 位。第 2 步在真实图库上发现，版面相同、文字不同的页面（扫描的杂志、
///          App 分享卡片）和同一秒连拍的不同照片，粗哈希距离也能 ≤ 4；细哈希能把它们和真正的副本分开。
/// 输入是缓存里的缩略图（已经按 EXIF 方向转正，编辑过的是编辑后的样子）。
/// </summary>
public static class PerceptualHash
{
    public const int SampleSize = 32;
    public const int FineSampleSize = 64;

    /// <summary>32×32 灰度的标准差低于这个值（几乎纯黑、纯白、纯色）时记为「不可比较」。第 0 步：1.08 万张里有 14 张。</summary>
    public const double MinStandardDeviation = 5;

    /// <summary>「不同版本」：粗哈希距离不超过这个值。</summary>
    public const int VersionMaxDistance = 4;

    /// <summary>「不同版本」：细哈希距离也不能超过这个值（第 2 步：真实图库里 0–9 基本都是同一张图，10 以上开始混进不同的照片）。</summary>
    public const int VersionMaxFineDistance = 10;

    private static readonly double[] s_cos32 = CosTable(SampleSize, 8);
    private static readonly double[] s_cos64 = CosTable(FineSampleSize, 16);

    /// <summary>cos((2x + 1)uπ / 2n)，u &lt; low，x &lt; n。</summary>
    private static double[] CosTable(int n, int low)
    {
        var t = new double[low * n];
        for (int u = 0; u < low; u++)
            for (int x = 0; x < n; x++)
                t[u * n + x] = Math.Cos((2 * x + 1) * u * Math.PI / (2 * n));
        return t;
    }

    /// <summary>任意尺寸的灰度图：按面积平均缩到 32×32 和 64×64，分别算粗哈希和细哈希。</summary>
    public static PerceptualHashResult FromGray(ReadOnlySpan<byte> gray, int width, int height)
    {
        var coarse = GrayPixels.AreaResize(gray, width, height, SampleSize, SampleSize);
        var fine = GrayPixels.AreaResize(gray, width, height, FineSampleSize, FineSampleSize);

        double mean = coarse.Average();
        double var = 0;
        foreach (var v in coarse) var += (v - mean) * (v - mean);
        double std = Math.Sqrt(var / coarse.Length);

        // 粗哈希：63 个交流系数的中位数取第 31、32 个的平均（和第 0 步测阈值时的算法一致）
        var c = LowFrequencies(coarse, SampleSize, 8, s_cos32);
        var sc = Sorted(c);
        var hash = Bits(c, (sc[31] + sc[32]) / 2)[0];

        // 细哈希：255 个交流系数，中位数取第 127 个（和第 2 步实验一致）
        var f = LowFrequencies(fine, FineSampleSize, 16, s_cos64);
        var fb = Bits(f, Sorted(f)[127]);

        return new PerceptualHashResult(hash, new FineHash(fb[0], fb[1], fb[2], fb[3]), std >= MinStandardDeviation);
    }

    /// <summary>汉明距离（0–64）。</summary>
    public static int Distance(ulong a, ulong b) => BitOperations.PopCount(a ^ b);

    /// <summary>二维 DCT 的左上角 low×low 个系数（先对每行做一维 DCT，再对列做）。</summary>
    private static double[] LowFrequencies(double[] sample, int n, int low, double[] cos)
    {
        var rows = new double[n * low];
        for (int y = 0; y < n; y++)
            for (int u = 0; u < low; u++)
            {
                double s = 0;
                for (int x = 0; x < n; x++) s += cos[u * n + x] * sample[y * n + x];
                rows[y * low + u] = s;
            }
        var coef = new double[low * low];
        for (int v = 0; v < low; v++)
            for (int u = 0; u < low; u++)
            {
                double s = 0;
                for (int y = 0; y < n; y++) s += cos[v * n + y] * rows[y * low + u];
                coef[v * low + u] = s;
            }
        return coef;
    }

    /// <summary>去掉直流分量后的交流系数，排好序。</summary>
    private static double[] Sorted(double[] coef)
    {
        var ac = coef[1..];
        Array.Sort(ac);
        return ac;
    }

    /// <summary>第 i 个系数 &gt; 中位数时第 i 位为 1（第 0 位是直流分量，总是 0）。按 64 位一段返回。</summary>
    private static ulong[] Bits(double[] coef, double median)
    {
        var words = new ulong[(coef.Length + 63) / 64];
        for (int i = 1; i < coef.Length; i++)
            if (coef[i] > median) words[i / 64] |= 1UL << (i % 64);
        return words;
    }
}
